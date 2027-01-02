# c2.dll 17.00.61030 (x86-hosted, amd64 target): verified pass order and back-end decisions

Everything here was read from the decompiled functions in `local/c2decomp/fn` (reader: `bin/rc c2read NAME
[--calls]`) and, where marked [M], measured on the real compiler with one pass switched off (`rccl`,
a byte patch of a copy of c2.dll; nothing is modelled). No third-party tool was used.

Sections 33, 38 to 42 and 50 to 54 came from agents that each had an area. A script they call `run/X.py` is `scripts/X.py` or `archive/agents/NAME/X.py`; their probe files
(`probe/`, `probes/`, `p/`, `pr/`) are in `archive/agents/NAME/probes/`, those of flt and agg in `agents/flt/run/p/` and `agents/agg/probe/`.

## 1. Per-function pass order (driver functions, in call order)

`dop2` 100fb730 -> `DoMultithreadedCompilation` -> per function: `ReadFunction` (reader + optimizer),
`WorkerThreadMain` -> `ProcessFunction` 10095cf0 (code generation), `EmitFunction` 10093810 (the rest).

1. `ReadFunction`: `dop2_GetInitialTuples`, `dop2_InitialOptsAndSetup` 100961b0, `dop2_PreLowerGlobalOpts` 1004ef00
   (calls `GlobalOptimize` 1009c270: the machine-independent optimizer).
2. `ProcessFunction` -> `dop2_Codegen` 100971a0: `MscConvertVolatileOps`, `InlCollectInfo`, `FgReturnValueMerge`,
   `VECT_CgTranslateToMachineDependent`, `MscTrackParameterAndFunctionUsage`, `MscSetDeadParamMap`,
   `MscPreLowerPeeps`, `FgInsertPragmas`, **`Lower`**, `MscVolatileCleanup`, **`LoProcessFormalParams`**.
3. `EmitFunction`:
   - `dop2_PostLowerPreRegAllocGlobalOpts` 10081d70: **`Peeps`**, `FgBuildFlowGraph`, `FgLoopRecog`,
     `MscRemoveAcyclicScopeEntryKills`.
   - `dop2_GlobalRegAlloc` 1016a620: (`FgEarlyTailDup`), **`Globregs`**, **`NColor`** (`_UseNewColor` set; `Color`
     is the old allocator, `LinScanRegAlloc` only without optimization).
   - `dop2_CodegenUpdate` 10092120: `StkSetStackAlignment`, `MdmSetFramePointerRegs`, `MdmInitParamShadowUsage`,
     **`StackPack::StkStackAlloc`**, `MdmCalculateFrameInfo`, **`MdmInsertEntryExit`** (prologue / epilogue).
   - `dop2_PostCodegenFlowOpts` 10091c10: `FgSimpleBranchPredict`, `FgDoLateFlowOpts(f,0)`.
   - `dop2_CodegenFinish` 10091c90: **`LoFinalLower`** 100b00b0 (final peepholes: xor reg,reg; add/sub -> inc/dec;
     lea -> mov; and 0 -> xor; sign-bit tests; test -> bt; call+ret -> jmp), `FgThreadDFOAndFreeDeadCode`,
     **`LateGlobalOptimize`** 1007bac0 (`LgoTrackZero`, `SsaOptimize`, `LgoOptimizeBackward`, `SsaPeeps`,
     `LgoDeadCode`), `MdmEarlyExits`, `MdmAvoidRetypeFaults`.
   - `dop2_FinalFlowOpts` 100486d0: `FgDoLateFlowOpts(f,2)`, `FgCodeMotion`*, `MdmOptimizeProlog`,
     `FgCoalesceLabels`*, `FgRemoveAllDeadCodeAfterBranchOrReturn`. (*) skipped when `func+0xe4 & 0x4a00000`.
   - `dop2_PreEncode` 10092050: `MscClean`, **`Schedule`** 100bf7e0 (gate below), `LoFinalRunAtEnd`.
   - `dop2_EncodeAndRelated` 1011b150: EH region work, `FgLowerSwitches`, `MdmEnsureNotIllegalEnd`, **`EncEmitFunc`**.

So the instruction scheduler is the last pass that reorders code; register allocation is before it; the late SSA
optimizer and the final peepholes run on register-allocated machine code.

## 2. The scheduler

- Gate (`dop2_PreEncode`): `Schedule` runs only when optimizing, and `(func+0xe4 & 0x4000000) == 0`, and the module
  flag `0x4000000` is clear, and **`(func+0xe4 & 0xa00000) == 0`**: a function with exception-handling state is
  never scheduled. [M] The 0x141d24ad0 draft compiled with /EHsc: identical output with `Schedule` switched off;
  without EH: 727 of 1,477 instructions change position. In the game image the test is: no C++ EH handler in the
  function's unwind record (`rcpe has_cxx_eh`). Open list 2026-12-21: 134 functions (923 KB) scheduled,
  81 (8 KB) with C++ EH not scheduled.
- Unit: a schedule block (`SchBlockTail` 10188910): tuples up to and including a BRANCH (kind 0x11), SWITCH (0x13)
  or LABEL (0x1a), before an EXIT (0x18) or a PRAGMA with opcode 0x597, cut after 0x50 tuples, and at serializing
  opcodes (`SchmdTupEndsSchBlock`: cli, lock-prefixed forms, fxsave, hlt, lfence, mfence, pause, prefetch, rdtsc,
  sfence, ud2, ...). Calls do not end a block (they are control points of the dependency graph). A block is scheduled
  when it has at least 2 instruction tuples (`SchNeedSchedule`).
- Per block: `DagBuildGraph` 5.8 KB (dependencies with latencies), `SchComputeStaticPriority` 100e65c0 (height =
  longest latency path to the block end; priority = weighted sum by a shift table at TLS+0x1140c of: critical-path
  flag, height, successor count, two more flags), `SchSchedGraph` 100e5440 (cycle loop).
- Selection (`SchSelectInstrs` 100e5600): the ready list is kept sorted by priority (node+0x30) descending, **ties
  by the original position (node+0x3a) ascending** (`SchAddToReadyList` 100e5ea0). Per cycle up to W instructions
  (W = TLS+0x11c3c from the machine table) are taken in list order, each needing a free functional unit
  (callback TLS+0x11c44 = `SchmdGetK8FuncUnit` for every target but Atom) and its earliest start time (node+0x34)
  reached. Successors get earliest = max(old, edge latency + unit delay + cycle). Dynamic priority
  (`SchmdComputeDynamicPriority` 100e5be0) adds one heuristic bit for a pair of ready instructions of the same
  decoder class. So the emitted order carries the original order only through ties.
- Machine model: `SchmdInitialize` 10191ec0: index 1 (Atom tables, `OpSchedInfoAtom`, `SchAtomGetFuncUnit`) when
  module flag byte 0x398 & 0x40, else index 0 (`OpSchedInfoK8`, `SchmdGetK8FuncUnit`). [M] /favor:AMD64 and
  /favor:INTEL64 give the blend order on the test function; /favor:ATOM differs.
- **Line numbers are rewritten after scheduling** (`Schedule`, the loop after `SchSchedGraph`): within a block and
  the same inline frame, a tuple whose line is lower than its predecessor's takes the predecessor's line (the first
  tuple takes the next non-zero line when lower than the tuple before the block; hidden lines 0xfeefee excepted).
  So in scheduled blocks the line table is a running maximum: an instruction's PDB line is an upper bound of its
  source line, and a source line can own no instruction at all. [M] listing of a 2-statement block: lines 4 and 5
  announced together, every instruction under 5.

## 3. Tuple kinds (byte at tuple+0xc, from the `Tuple::Make*` constructors)

Leaves: 1 REG, 2 SYM, 3 DATAADDR, 4 CODEADDR / LABELREF, 5 EA, 6 INDIR, 7 INTCONST, 8 FLOATCONST, 0xa REGSET,
0xb SYMSET. Instructions: 0xc INSTR, 0xe CALL, 0xf RETURN, 0x10 QUESTION, 0x11 BRANCH, 0x12 INTRINSIC, 0x13 SWITCH,
0x14 EXCEPT, 0x15 TUPLIST, 0x16 PRAGMA, 0x17 ENTRY, 0x18 EXIT, 0x19 BLOCK, 0x1a LABEL, 0x1b SPLIT, 0x1d CASELIST,
0x1f DOLOOP. Tuple fields used above: +4 next, +8 opcode, +0xc kind, +0xd bit0 = instruction, +0x18 previous,
+0x20 line (ushort, relative to the function's base line).

## 4. Pass switches on the real compiler (`rccl`)

| key | patch | effect |
|---|---|---|
| nosched | `Schedule` 100bf7e0: first byte -> C3 | emitted order = order after register allocation and late opts |
| nolgo | `LateGlobalOptimize` 1007bac0 -> `ret 8` | no late SSA optimizer |
| nopeeps | `Peeps` 100805c0 -> `ret` | no post-lowering peepholes |
| nocodemotion | `FgCodeMotion` 10048d90 -> `ret` | |
| nolabels | `FgCoalesceLabels` 100b2c30 -> `ret` | |
| noprolog | `MdmOptimizeProlog` 100487a0 -> `ret` | |
| nofoldcheap | `NColFoldTooCheap` 10066040 -> `ret` | register allocator without its cheap-fold step |
| nosubsume | `NColSubsumption` 1009ab40 -> `ret` | register allocator without subsumption (copy merging) |

[M] Footprint of each pass on one function (the 0x141d24ad0 draft built without EH, 1,870 instructions; rows that
change when the pass is switched off): Schedule 984 (same instructions, other order), NColSubsumption 1,740 (+167
instructions), Peeps 510 (+41), NColFoldTooCheap 340, LateGlobalOptimize 151 (-28), MdmOptimizeProlog 24,
FgCodeMotion 0, FgCoalesceLabels 0. Every switched build compiles and links its listing normally.

## 5. Debug records the game PDB has per function (checked on 0x141d24ad0, raw record kinds)

S_GPROC32, S_FRAMEPROC, S_UDT, S_REGREL32 (parameters' home slots and stack-resident locals), S_END. No S_REGISTER,
no S_LOCAL / S_DEFRANGE, no S_BLOCK32, no inline sites for that function: register variables leave no record.

## 6. Register allocation (NColor 10066390), read 2026-12-21

Call order: `NColBlockInfo`, `NColCanon`, `NColMdPerFuncInit`, `NColInitializeSyms`, `NColDoLiveness`,
`NColBuildInfo`, `NColSubsumption`, `NColFoldTooCheap`, `NColBuildSpillAvoid`, **`NColPrioritizeCandidates`**, then
`NColProcessCandidate` for each lifetime in that order, `NColPostspill`, `NColInsertPhysregSpills`,
`NColRewriteCandidate` for each, `NColSinkStores`, `NColAdjustTransferSpills`, `NColRemovePlaceholders`,
`NColDetectDuplicateSpills`.

**Processing order** (`NColPrioritizeCandidates` 10184d70, `NColSortAndOrderLists` 10185200, comparator
`NColColPriorityCompare` 1018e350): every lifetime goes into one of six classes, the classes are processed in this
order, inside a class by priority descending, ties by lifetime index ascending (the address of the 0x5c-byte record:
creation order):
 0. float / vector (type class outside 1..4), lifetime inside one block
 1. float / vector, lifetime over several blocks
 2. integer, one block
 3. integer, several blocks
 4. integer, one block, whose only definition uses constants only (`NColUsesOnlyConsts`)
 5. integer, several blocks, constant definition
**Priority** (lifetime+0x48): one block: `K - length` in tuple numbers (the shorter lifetime first). Several blocks:
sum over the blocks of its ranges of `(C - cost[b]) * appearances_in_b * 8` for a block with appearances and
`-cost[b]` for a block without, each shifted left by `2 * loop depth of b` when loop information exists. `C` =
TLS+0xf698 value + 4, `cost[b]` = TLS+0xf69c[b]. `NColMdAdjustPriority` 10185150: in a function with loops the
class-3 lifetime whose priority exceeds 16 x the highest class-2 priority is moved to the front of class 2.
**Register order** for an 8-byte integer lifetime (`NColMdGetPrefRegOrder` 1009e500, tables 10002704 / 1000553c,
register ids 1 rax 2 rcx 3 rdx 4 rbx 5 rsp 6 rbp 7 rsi 8 rdi 9..16 r8..r15):
 1. rax, rcx, rdx, and any of rbx, rdi, rsi, rbp whose per-function state flag 0x10 is set (already in use)
 2. r8, r9, r10, r11
 3. rbx, rdi, rsi, rbp not yet in use (in that order: rdi before rsi)
 4. r14, r15, r12, r13 (in that order)
 5. last: the registers on the symbol's list at sym+0x44 (set by `NColMdAddToPreferences` 10069010 for a symbol that
    is the base or the index of an address in opcodes 0x114 / 0x13b: three preset lists, base-only, index-only,
    both; an encoding penalty list, not a wish list)
Float / vector lifetimes take fixed tables (`NColMdGetRegOrder` 1009e410): xmm0..xmm15 in order for every size.
A window of at most 15 tuples around the end of a lifetime that has a partner (lifetime+0x38) is registered as a
register preference range (`NColAddRegPrefRange` 101850c0): the "parameter / copy window".
`NColDeterminePhysregAvail` 10069570 is read (choice, below; what it says backwards: section 33). Not read yet: `NColProcessCandidate`,
`NColBestCoverage` (splitting), `RegAttrib` bit 0 and the state flag 0x10 (taken as callee-saved and
already-used from the table shapes; to be confirmed by measurement).

### 6.1 The probes, explained by the allocator's own records (rcncol, 2026-12-22)
The four probes of 2026-12-21 looked unexplained only because I had guessed the instruction order. Read out of the
running compiler (own tracer, rctrace), probe 1 `ext(a); return a->a + b->b + c->c;` is, at NColor entry:
`c <- r8; b <- rdx; a <- rcx` (parameters are copied in REVERSE order), `rcx <- a; call; t <- [b+4]; t += [c+8];
t += [a]; eax <- t` (GlobalOptimize reassociated the sum to b, c, a: see section 7). Processing order and choices:
| # | lifetime | range | priority | offered first | taken |
|---|---|---|---|---|---|
| 0 | t (sum) | 11..15 | 15 | rax (partner) | eax |
| 1 | b | 6..11 | 14 | rdx (partner, not free over the call) | rbx |
| 2 | c | 5..12 | 12 | r8 | rdi |
| 3 | a | 7..14 | 12 | rcx | rsi |
All as section 6 says: one-block priority = (tuple count 19) - (end - start); tie c / a by lifetime index; first
callee-saved in order rbx, rdi, rsi. Loop probe (runs/probes/p5.cpp) likewise: the class-3 lifetime moved to the
front is `idx` (796 > 16 x 36), then first (36), t153 (36), walk (796), total (619), count (252); t153 skips rax
because rax lies in `total`'s preference window before the return, and takes ecx.

Exact rules confirmed or corrected by reading + trace:
- **Lifetime index** (the tie-break) = order of FIRST APPEARANCE in the tuple list at NColor entry, destinations of a
  tuple before its sources (`NColInitializeSyms` 1017a350: one counter for operands without a preset register, a
  second counter for preset ones). Declaration order plays no part in the allocator itself.
- **Tuple numbers** count every tuple of the list, labels / block / pragma markers included (`NColDoLiveness`).
- `NColMdAdjustPriority`: threshold = 16 x the highest class-2 priority (at least 16); the class-3 lifetime with the
  strictly highest priority above it moves to the front of class 2; the list is walked in reverse creation order,
  so of two equal maxima the LATER-created one moves. Not done when the function flag func+0xe4 & 0x80 is set.
- Not optimising for speed (thread data +0xdcf4 == 0): no classes, no priorities: lifetimes are processed by index
  DESCENDING (`NColPrioritizeCandidates` first branch). To be checked: which switches / pragmas clear +0xdcf4.
- Preference window of a lifetime with a partner register: 15 tuples from the copy at the start of a range, or 15
  tuples before the copy at its end (lifetime+0x54 = the copy's tuple number). These are tuple NUMBERS: labels, markers and the two
  placeholder tuples (op 0x577) a struct copy leaves behind count.
- **Choice** (`NColProcessCandidateRegion` 10068680, `NColDeterminePhysregAvail` 10069570):
  1. offered first: the registers found by `NColIdentifyExtraPhysAvail` (first region of a lifetime only), then
     the partner list of `NColDeterminePhysregUseable`; a register of the symbol's penalty set (sym+0x44) is
     tried only in a second walk. The first one free over every range of the region is taken.
  2. then the fixed order of section 6. A register is "free" if its availability regions cover all ranges; at a
     range start that coincides with the register being released by the same tuple, and at a range end that
     coincides with the register being defined by the same tuple, sharing is allowed unless the lifetime is
     itself a source (start) / a destination (end) of that tuple.
  3. a free register that lies in ANOTHER lifetime's preference window overlapping this region's first range is
     set aside (taken only if nothing else is free).
  4. a callee-saved register (RegAttrib bit 0) ends the walk at once; a caller-saved one is taken at once only if
     it has been free for at least 1 tuple (3 for non-integer classes) before the region starts, otherwise it is
     remembered (longest gap wins) and the walk goes on; the remembered one beats a callee-saved one.
  5. nothing free over the whole region: `NColBestCoverage` (partial cover, the rest becomes a new region), or
     folding / memory replacement / `NColTryToImproveAllocation` / `NColMakePhysregAvail` (not read yet).

## 7. Pass boundaries seen from inside (rcil, 2026-12-22)
`rcil FILE.cpp` prints the function's tuple list at GlobalOptimize enter / leave, Lower enter / leave, Peeps
leave, NColor enter / leave, Schedule enter / leave, EncEmitFunc enter. Tuple and operand layout: the module
docstring (read from Tuple::CmpLeafs, CmpMemRefFields, FindSrcSym, FindDstSym). Probe 1:
- as read from the front end: `arg <- a; call ext; t65 <- a+0; t66 <- b+4; t67 <- [t65] + [t66]; t68 <- c+8;
  t69 <- t67 + [t68]; return t69`: source order, one tuple per operator.
- after GlobalOptimize: `t70 <- [b+4]; t72 <- t70 + [c+8]; t69 <- t72 + [a]`: the sum was reassociated and its
  operands SORTED (b, c, a). The sort key is the next thing to read (GlobalOptimize's reassociation).
- Lower folds address temps into memory operands and makes two-address forms; Peeps removes the copies;
  LoProcessFormalParams adds `c <- r8; b <- rdx; a <- rcx` (reverse order) before NColor.
- variable names survive to the allocator (symbol +4 -> front-end record -> +4 name, e.g. `walk$1`).

## 8. Operand order of sums and products (GlobalOptimize, `Factoring` / `FactCanonSort` 100ac2c0), read 2026-12-22

Read from the decompile, then confirmed on the running compiler (scratch hooks on `FactCanonSort` enter / leave,
probes runs/probes/f1.cpp, f2.cpp). Source operand order of an associative-commutative chain is ERASED: the
optimizer keeps one node per chain (`a + b + c + 5` = one node, opcode 0x52c add, 0x52e mul; the same code handles
0x531 0x532 0x533 0x53f 0x540) and sorts its operand list.

- **Sort**: a merge sort of the operand list by a 32-bit key stored at operand+0x18, DESCENDING, stable (equal keys
  keep source order). Nested chains are sorted first (recursion), then the node's own key is computed.
- **Key of a leaf**
  - variable (operand kinds 1, 2) whose symbol has no definition tree: `0x10000 | h`, `h = hash(symbol number)`;
    for symbol numbers below 2048 `h = number * 32`, above it wraps:
    `h = (((x << 5) >> 16) ^ ((x & 0x7ff) << 5)) & 0xffff` with `x = (number >> 16) ^ (number & 0xffff)`.
  - temp whose symbol points at its definition tree (sym+0x18): the key of that tree if the tree's byte +0x24 is 2,
    else 0 (seen: the result temp of a call has key 0 and sorts LAST).
  - integer / float constant (kinds 7, 8): the hash of its value only (bit 16 clear): constants sort after every
    variable. Small integers hash to themselves.
  - memory operand (kinds 5, 6) with a plain base symbol and displacement 0: `0x10000 | ((opcode - 0x4f6) +
    fold16(displacement) + 256 * hash(base))`, e.g. `[a]` with a = symbol 3: 0x16008.
  - memory operand whose address is an expression (`[b + 4]`): the key of the address node `b + 4` (below).
- **Key of a node** (an expression operand): `rank << 24 | count << 16 | hash16`. `count` = 1 + sum of the operands'
  counts (leaf count 0... as stored in byte +0x1a), `rank` starts with the first operand's rank and per further
  operand r: `rank < r -> r + 1`, `rank == r -> rank + 1`; +7 for node kind 0xe, +5 for kind 0x12.
  `hash16 = (opcode - 0x4f6) + sum(key16(operand i) << (i mod 8))` over the operands in SORTED order.
  Example `b + 4` (b = symbol 2): 0x40 + (4 << 1) + 0x36 = 0x7e -> key 0x0102007e; `c + 8` (c = 1): 0x01020066.
- So inside one chain: deeper sub-expressions first, then (same rank / count) by hash; among plain variables the
  HIGHER symbol number first; `[p + d]` operands by `32 * number(p) + 2 * d`; `[p]` (offset 0) after all displaced
  ones; constants last. Lowering emits the chain left to right (`t = op1; t += op2; ...`), so the instruction order
  of a chain in the game's code IS this sorted order.
- Probe 1 `a->a + b->b + c->c` (a = 3, b = 2, c = 1): keys 0x0102007e (`[b+4]`), 0x01020066 (`[c+8]`), 0x16008
  (`[a]`) -> order b, c, a: exactly the code the compiler emits. `w + z + y + x` and `x + y + z + w` give the same
  node (x 0x10080, y 0x10060, z 0x10040, w 0x10020).

**Symbol numbers** (sym+0x20; per function, measured with a hook at GlobalOptimize entry):
- parameters in REVERSE order: the last parameter is 1.
- then the function's own locals in order of FIRST REFERENCE in the body, not of declaration: `int c, b, a; a = ..;
  b = ..; c = ..;` numbers a, b, c exactly like `int a = ..; int b = ..; int c = ..;`. A declaration without an
  initializer does not take a number; nested scopes do not matter.
- then the symbols of inlined callees, appended per expansion in the callee's own order (its parameters reversed,
  then its locals): caller q 1, p 2, a 3, b 4, c 5, inlinee (t, s, m) -> 6, 7, 8.
- compiler temps start at 64 in small functions (t64, t65, ...). What happens above 63 user symbols: not measured.

**Inverse.** A chain in the game's code with operands in the order A, B says key(A) >= key(B). For plain locals:
A was first referenced AFTER B (or is an inlinee's symbol and B the caller's). For fields `p->x + q->y`:
`32 * n(p) + 2 * x >= 32 * n(q) + 2 * y`. Swapping the operands in the source text can never change such an
order; only the order of first references (declarations WITH initializers, statement order, which callee is
inlined first) can. Not read yet: the two-operand canonicalisation outside chains (`GoptCanonicalize` 10110030,
`OptTdCanonTree` 1004c1f0) and compare operand order.

### 8.1 Commutative opcodes and the commutative peephole (read 2026-12-22)

- `Tuple::IsOpcodeCommutative` 100a2a90: exactly 0x52c, 0x52e, 0x531..0x533, 0x53f, 0x540: the same set
  `FactCanonSort` sorts. Every other operator (0x52d subtract, 0x53d compare, 0x552 select, ...) keeps its operands
  in source order and only gets a key.
- Dead locals take numbers too: `int d0 = 0, d1 = 0, d2 = 0;` as the first statement shifts every later local by 3
  (probe f4.cpp: a 2 -> 5, b 3 -> 6) and leaves the code unchanged. In a large function the temps and the
  inlinees' symbols follow the function's own locals, so K such pads shift all of them by K.
- `PpCommutativePeep` 10199810 (Peeps, on lowered tuples; called for a commutative two-operand tuple T whose two
  sources are different register symbols S1, S2). Let P be the tuple before T. If P is a copy (or has opcode
  0x155 / 0x15a) that defines S1 from X, and X is NOT a register leaf (a memory operand) or
  `PpIsStoreDstSameAsSrc2(T)` holds, and (S1 is used once, or T also writes S1), then the two are rewritten:
  `S1 = X; S1 = S1 op S2`  ->  `S1 = S2; S1 = S1 op X`. So a commutative op whose FIRST operand was just loaded
  from memory is turned into register copy + op with the memory operand; which operand ends up as the memory
  operand of `add / and / andps ...` is this rule on top of the chain order of section 8.
- Key model check (rcchain check): on probe f1.cpp all 80 operand keys, 40 of 40 node keys and 28 of
  28 chain orders recomputed by the model equal the compiler's. Rank rule as implemented: first operand's rank;
  a later operand with a higher rank r gives r + 1, an equal one gives rank + 1 (not yet seen: the r + 1 case).

### 6.2 (old) probe table
 (real compiler, /O2, `int f(S* a, S* b, S* c)` with a call, 2026-12-21)
| source | callee-saved registers |
|---|---|
| `ext(a); return a->a + b->b + c->c;` | b rbx, c rdi, a rsi |
| `ext(a); return a->a + b->b + b->c + c->c + c->d + c->a;` | b rbx, a rdi, c rsi |
| `ext(c); return c->a + b->b + b->c + a->c + a->d + a->a;` | b rbx, a rdi, c rsi |
| locals `x = a->n; y = x->n; z = y->n; ext(a); return x->a + y->b + z->c;` | z rbx, y rdi, x rsi |
The middle parameter takes rbx in all three, whatever the use counts: the class / priority order of section 6 alone
does not give this. `NColProcessCandidate`, `NColDeterminePhysregAvail` and the split of a parameter that is also
the call argument are the next functions to read before any register rule is used as an inverse.

### 8.2 The two operand sorts and which one decides (read from disassembly, measured 2026-12-22)
- Expression optimizer: `OptLeftWeightTree` (100abf60) walks a tree bottom-up. For the commutative operations (0x52c, 0x52e, 0x531, 0x532, 0x533, 0x53f, 0x540 and commutative intrinsics) it sorts the operand list with the generic merge sort (1016ede0, comparator `OptCmpHashVal` 100aabb0), descending by key, and stores the sorted head into the node at 100ac148 (node in edi, head in eax). Each operand's key was stored by the parent's loop (100ac000) before the sort; the node's own key is computed after the sort from the operand keys in list order.
- Factoring: `FactCanonSort` (100ac2c0) carries its own bottom-up merge sort; single exit at 100ac61f (node in ebx, head in eax), then the node key at +0x18. Operand lists are singly linked through +4.
- Known-answer measurement (MovieImpl::Advance without its 1,025 unused locals, 69 rows): the six lists the model predicts, forced in the expression optimizer's sort alone -> 0 rows; forced in the factoring sort alone -> 69 rows. The emitted operand order is the order left by the LAST expression-optimizer sort of that structure.
- A forced order holds only when the keys stay with the positions; otherwise the node's hash changes and the parent list turns on its own.
- Inverse: rcflip (oracle) + rcplace (unused-local placements; 96,256 settings = 1,737 distinct outcomes for Advance; 69 -> 0 rows in 81 s).

## 9. Frame slots of locals (`StackPack`), read 2026-12-22, confirmed live with rcstack
Runs in `EmitFunction` after Peeps / Globregs / NColor and before the late flow passes, final lowering and the
scheduler. Entry `StackPack::StkStackAlloc(func)`:
- `NeedFreshStack()` (thread data +0xdcdc non-zero: unoptimized code or a GS-buffer mode) -> `StkBuildFreshStack`:
  no packing, automatics allocated one by one.
- otherwise `StackPacking(func)`: `Init`, `CollectStackElements`, `EnumerateStackElements`, `ColoringStackLocals`
  (`ComputeLocalLiveness` + `ComputeLiveOnDef`; skipped when this+0x14 is set), `ColorStackElements`.

**Element list** (`CollectStackElements`, `FindStackElementInTuple`, `AddStackElement`): parameters first (operands
of the first kind-0x17 tuple); then every block in list order, every instruction tuple (flag bit 0; group tuples
kind 0x15 / opcode 0x555 through their sub-list; opcode 0x577 skipped), source operands before destination
operands: every symbol operand (kinds 2/3) of class 3 (temp), 4 (automatic) or 5 (parameter) and every memory
operand (kinds 5/6) whose base symbol is of those classes counts ONE reference of that symbol. The list
(this+0x1c, linked through sym+0x34 / +0x38) is kept sorted by SIZE ascending. A new element goes behind all
elements of its size with count 1. Each further reference adds 1 and moves the element in front of the elements of
the same size whose count is STRICTLY smaller. So inside one size: count descending, ties in the order in which
the counts were reached. `EnumerateStackElements` numbers the list (sym+0x40).

**Colours** (`ColorStackElements`):
1. each parameter gets its own colour with its fixed home offset;
2. the other elements in list order: an element flagged sym+10 & 4 interferes with everything; an element may join
   a parameter's home slot (only when func+0x9c is set and thread data +0x116b8 is clear; size and alignment must
   fit; no interference); else `colorElemental`: walk the local colours from the LAST created backwards and join
   the first one with `size <= 2 * colour size`, packing on and no lifetime overlap (colour count += element
   count; colour size grows to the element's size); else a new colour at the end (size, alignment by type, count);
3. the total adds every colour's size ROUNDED UP TO 16 (a colour that grows adds round16(new size) - its old size).
   Total <= 0x80 and no GS-buffer mode: NO sort. Otherwise `QSortColors(first local colour, last, 1)`;
4. space is handed out in the resulting colour order by `allotemp(size, align)`: sequential from the lowest
   offset, the size rounded up to the alignment, the offset aligned; every member of a colour gets the colour's
   offset. The whole local area is then a multiple of 16 bytes.

**The sort** (`QSortColors(lo, hi, dir)`): the compiler's own quicksort, NOT stable: pivot = the middle element,
swapped to `lo`; an element goes to the left part when (same GS level and pivot density < its density) or (GS
levels differ and the direction rule says so); pivot swapped into place; left part by recursion, right part by
loop. **density = count * 1000 / size (integer division), sorted descending.**

Consequences for the inverse:
- the frame order of locals (above 128 bytes of locals) is decided by reference density, not by declaration order;
- equal densities are ordered by the quicksort's mechanics on the pre-sort array, whose order is the colour
  creation order = element list order (size ascending, count descending, order in which counts were reached);
- the counts are the operand references in the instruction stream AT FRAME TIME (references removed later by the
  late flow passes still count; references folded away before do not);
- a requirement "local A below local B" read off the game's displacements is therefore a requirement on counts
  and on first-reach order, which source edits change (one more / one fewer reference, another statement order).
Not read yet: `ComputeLocalLiveness`, `ComputeLiveOnDef`, `align_base`, `StkAllocateTemp`,
`MdmCalculateFrameInfo` (locals-area offset -> rbp / rsp displacement), `EhFuncletStackAlloc`.
Measured on 0x140c63ac0's draft: 43 elements, 42 colours, 6 parameter slots, sorted range [6, 41]; model = compiler
for the list order and the colour order after the sort.

### 9.1 The layout inverted: which cells of the frame are one object (`rcframe`, 2026-12-23)
The bytes show cells (offset, width, references, address taken); the source needs objects. The layout rule cuts the
choice down: without a sort the sizes rise with the offset, with a sort the densities fall; an object ends where the
next one begins (less that one's alignment), so a hole belongs to the object below it.
- `lay(objects)` is the forward rule; it reproduces the compiler's offsets for 67 of 67 functions without shared
  cells. The reference counts read from the final code equal the compiler's counts in 70 of 101 functions, elsewhere
  they differ by one or two (later passes add or remove references). So inside one size the count order only weighs;
  sizes and clear density differences decide.
- `fit(area, cells)` lists every partition the rule allows (dynamic programming over the cells; per object a size and
  the smallest alignment that puts it where it is), cheapest first. The cost is how often, on the true sources of 70
  functions, a cell begins an object of its own: a cell whose address is taken in 88 of 120 cases; a cell that is only
  read or only written in 4 of 258; a cell that is read and written in 3 of 43 behind an object with an address, in 23
  of 25 behind a plain variable.
- What stays open after that: a big object whose inner parts have their address taken (0x14068f1b0), the end of an
  object whose tail nobody touches, and which of two equal neighbours are one array.

### 6.3 Priority formula of the allocator (`NColPrioritizeCandidates`, `NColBuildInfo`), read 2026-12-22, confirmed exact

Confirmed with `rcncol` (`prio_model`): 217 of 217 lifetimes on two versions of one 3.9 KB function.

- **Pressure of a block** (per-thread array, one int per block): the number of distinct candidate lifetimes that are
  live anywhere in the block (live at the block end, plus every one that becomes live while the block is walked
  backwards). **C** = the highest pressure of any block + 4.
- **One-block lifetime** (first and last appearance in the same block): priority = K - (end - start), K = the number
  of tuples of the function (second argument of the prioritiser).
- **Multi-block lifetime:** walk every range of the lifetime, and inside a range every block from the block of the
  range start to the block of the range end. A block with n appearances of the lifetime adds
  `(C - pressure) * n * 8`; a block without appearance subtracts `pressure`. When the function has loops, each term
  is shifted left by twice the loop depth of the block. The appearance list is consumed in order across the ranges.
- **Class:** float / vector one-block 0, multi-block 1; integer one-block 2, multi-block 3; an integer lifetime whose
  only definition is a constant 4 (one block) / 5. Lifetimes are taken class by class, inside a class by priority
  descending, ties by lifetime index ascending. A target hook (`NColMdAdjustPriority`) runs afterwards.

What moves a priority, read off the formula (the inverse):
- one more block with an appearance: + (C - pressure) * 8 << 2*depth (768 at depth 1 with C 48, pressure 24);
- an appearance inside a loop is worth 4x per loop level; a spanned loop block without appearance costs 4x too;
- every block the lifetime merely crosses costs its pressure, so starting a lifetime later / ending it earlier
  raises the priority;
- blocks merged AFTER allocation (late tail merge) count separately at allocation time.

## 10. A stored value carried past a loop (SSA partial availability), measured 2026-12-22, partly read

Shape in machine code: a field is stored (say 0) before a loop, a callee may change it inside the loop, the field is
read after the loop. The compiler can keep the stored value in a register for the path that skips the loop and
reload only on the path through the loop (the zero-trip jump lands after the reload).

Measured on small probes (`runs/probes/pre`, flags `/O2 /GF /MD /GS- /fp:fast /GR`):
- it happens only when NO call lies between the store and the loop in IL order (plain stores then loop; calls made
  as constructor arguments before all the stores; calls made by earlier member initialisers before the store);
- any call after the store (virtual or not, result stored into the object or not), the loop inside an inlined
  template helper, the field in a base class, an inner scope: all give one plain reload at the join;
- an explicit local assigned after a guarded do-while always gives the skipped reload.

Read so far: `SsaPotentialPRE`, `SsaPartiallyAvailable`, `SsaGoptPartial` (they clear the SSA definition links of
uses that are only partially available so a later pass rebuilds them), and the call kill `SsaOptKillWithCall` (a
call walks the set of symbols it may write and marks each one's reaching value as killed). Not read: where the
copy to the register is created and the condition that decides between "forward" and "reload at the join".

## 11. Late saves of callee-saved registers ("shrink wrapping", `MscShrinkWrap`), read 2026-12-22, recorded live with rcwrap

Where it runs: frame layout (`MdmCalculateFrameInfo`) calls it, after `NColor`, before the late flow optimisations
(tail merging comes AFTER it, so two copies of a tail that end up as one in the final code are still two blocks here).

Gate (`MdmCanShrinkWrap`): optimise for speed and a handful of function flags are clear. CORRECTED 2026-12-23: loops are NOT
needed (copy exi, probes c1..c4; our compiles of 0x1412bc9c0 and 0x1400ebb00).

Steps (per function, repeated until nothing changes; 13 rounds on CreatePath):
1. Candidates = callee-saved registers the allocator marked used (general and xmm6..xmm15).
2. Flow graph, dominators, loop graph and post-dominators are rebuilt.
3. Needs (`MscSWGatherLiveness`): a block needs a register when one of its instructions names it. The need is then
   copied to the block's immediate dominator, and on up the dominator chain, for as long as the USING block
   post-dominates that ancestor. It stops at the first ancestor the using block does not post-dominate. Blocks of
   one loop share their needs.
4. Region of a register = blocks that come after some needing block AND before some needing block
   (`MscSWReachOut` over predecessors, `MscSWReachIn` over successors, both iterated to a fixed point, then ANDed).
5. Save points (`MscSWSaveRestoreLoc`): a region block none of whose predecessors is in the region gets the save at
   its top; otherwise the save goes on the edges coming from predecessors outside the region. Restores mirror this
   on successors.
6. Several save points for one register are replaced by ONE (`MscExpandSaveLoc`): the nearest block that dominates
   all of them and does not yet carry the register. Step 3 is NOT repeated for the new block, so this block is
   where the save stays.
7. A register whose save points cannot all reach the exit falls back to the prologue
   (`MscSaveLocationsDontReachExit`).

Inverse use (from the game's bytes): the block that holds `movaps [rsp+N], xmmK` / `mov [rsp+N], rK` is either
(a) the highest dominator D of a using block U with U post-dominating D (one using block, or one that
post-dominates the others' common entry), or (b) the nearest common dominator of several using blocks none of
which post-dominates it. Case (b) with two copies of the same tail = the source repeated the expression in two
arms (an early `return f(x)` inside a helper is the usual cause); case (a) = one copy at the join.

Measured on CombatBehaviorMaintainOptimalRange::CreatePath (0x14118cd50): draft has the abs-mask register xmm14 named
in two arm blocks (B32, B35) -> save at their common dominator B28. The game saves it one level higher, at B23, next
to xmm12 / xmm13 (whose using block B28 post-dominates B23). That is case (a): ONE using block at the join.

Not read: `MscExpandRestoreLoc`, `MscSWPrepRestoreAirlocks`, `MscSWRestoreAtEndOfBlock`, the unwind records.

## 12. Register or memory operand for a constant ("fold" decision of the allocator), read 2026-12-22, recorded live with rcfold

Constants and globals that `Globregs` turned into register candidates (`name$1`) get a load placed directly before a
use in every block where the value is not already available. The allocator then decides per candidate, and once more
per callee-saved register.

Per candidate (`NColProcessCandidate` -> `NColProcessCandidateRegion`), only when optimising for speed:
- More than one load (definition) -> the candidate is never folded (measured: `NColCanRecalc` answers 0); it keeps
  its register. Net benefit is recorded as "cannot fold".
- One load: every use is asked whether it could take the constant as a memory operand instead
  (`NColMdNoFoldBenefit`; 1 for an `andps reg, const`). If every use can:
  benefit = sum over uses of (use benefit << 2 x loop depth of the use);
  cost    = (cost of the load << 2 x loop depth of the load) x number of loads; the load costs 1 in a function
  with loops (`MdmDefCost`; loop-free functions use other numbers).
  cost < benefit -> the candidate keeps its register and records net = benefit - cost; otherwise the load is deleted
  and every use reads memory (`NColFoldAwayRegion`).

Per callee-saved register, after all candidates (`NColPostspill`, `NColSpillAllocatedReg`,
`NColUpdatePhysregAvail`, `NColAddComponentUses`; corrected 2026-12-22 after recording the pass with rcfold):
1. A total is kept per callee-saved register. Every assignment of a region to the register adds the region's net; a
   region whose net is "cannot fold" (everything that is not a foldable candidate: every ordinary variable) sets the
   total to "cannot fold" for good. Nothing subtracts. Registers named in the code start as "cannot fold".
2. After all candidates: total 0 or "cannot fold" -> nothing happens. Otherwise the threshold is 3 in a function with
   loops, 10 (general) / 12 (xmm) in a loop-free one; a total below it starts an ATTEMPT to give the register up.
3. The attempt walks the lifetimes in index order (= order of first definition) and stops for good
   - at the first lifetime that is an input of a value the allocator recomputes at its uses instead of keeping it
     (for example `lea rcx,[rbx+0x18]` redone before each call), whatever register that lifetime is in;
   - at the first use of a region in this register that cannot take the constant as its own memory operand, or
     when the load has a register source and cannot be redone.
   Every region in the register that passes is folded away (the constant becomes a memory operand).
So "one load, two uses" is dropped only if (a) nothing but foldable candidates ever sat in the register, (b) no
lifetime defined earlier is an input of a recomputed value, (c) every use can fold. The earlier text here
("net below 3 -> given up") was step 2 alone.
Proof on a solved function: 0x141d05bf0 keeps a sign mask in xmm13 with one load and two flat uses: total 1, attempt
made, the walk stops at lifetime #1 (an input of a recomputed address).
Corpus (`rcconst scan`): 1,622 game functions keep a read-only constant in a callee-saved xmm register
that holds nothing else; 73 with one load and 1-3 uses outside loops.

Measured on CreatePath: draft (abs mask loaded twice, in two arms) -> "cannot fold", xmm14 kept. Same source with one
`fabsf` at the join -> one load, two uses, net 1 -> xmm14 given up, both `andps` read memory, 52 differing rows.
The game keeps xmm14 with one load and two uses in the final code AND saves it at the join's dominator, so at
allocation time its candidate had either four or more uses (two merged away later), a use inside a loop, or a second
load. Open at the time of writing.

Before the allocator, `NColHandleWorthlessCandidates` (called from `Globregs`) drops a `name$1` candidate whose
weighted use count does not pay for its loads and stores (weight = 1 << loop depth, cap 32).
`NColFoldTooCheap` only handles values computed from registers, not constant loads.

Not read: `NColMdNoFoldBenefit` return values in full, `NColCanRecalc`. Load placement of `Globregs`: read in part
(checkpoint UPDATE 10: `Enterloads`, `AvoidAirlocks`, `GetEnterInsertPoint`).
**12.9 When a value is computed again at its uses (`NColCanRecalc` 1009ae10, read).** Not when it has several definitions that
are not all the same instruction with a constant or address operand; a second destination; a side effect; a source that is a
physical register; a source variable whose lifetime was joined with this value; a source variable that changes inside the
value's life (`NColCandModifiedInLife`); more than one memory or symbol operand, or one `MscAvoidGlobalRefetching` forbids.

## 13. Symbol numbers: what the operand-order hash is computed from (read and measured 2026-12-22)

The key that sorts the operands of a commutative node (section 8) ends in a 16-bit hash of the operands' symbol
NUMBERS. So two sources with the same code can differ in operand order only through numbering. The numbering is
deterministic and replayable (`rcalloc` records it, `rcpool` replays it exactly).

**Pools.** A number is a slot in a pool of 32. One counter per function hands out pools; a class list takes the next
pool when it has no free slot. Four pools exist at the start. Lists: class 3 (expression temporaries; freed numbers
are reused through a free list), classes 4 and 5 together (locals, parameters, the optimizer's variable-like
temporaries), class 7 (globals), class 15 (hash variables). The variable hash of a non-register symbol is
((number & 0x7ff) << 5) ^ (number >> 11): the slot inside a 2,048 block decides, the block index only toggles low
bits. Key sums wrap at 65,536.

**Who makes class-4 numbers** (Advance, 2,302): user variables and inlined locals / parameters (1,744), field parts
of structs (432, below), initial ones (126).

**Class 15 = one per NEW entry of the global optimizer's expression hash table** (an assignment that finds no
entry, and the table build's own entries). Advance: 4,186. The pool that a class-4 temporary of GlobalOptimize gets
after its list's pool is full therefore depends on how many distinct hashed expressions exist at that moment.

**Field parts of a copied struct.** When local copy propagation replaces a use of a dummy copy of a struct symbol,
the use becomes a retyped part of the source symbol (owner, offset, type): a new class-4 symbol per field. A field
at a non-zero offset takes two numbers (an untyped part, then the typed one), offset 0 takes one. They are made in
the order the copy's statements run, so for a copy helper that assigns fields one by one: in the order of its
statements. Measured on Advance (`runs/pool/equivs.py`): helper order 0,4,20,8,12,16,24,28 -> v3686, v3688,
v3690, v3692, v3694, v3696, v3698, v3700.

**Levers, measured (flags /O2 /GS- /MD /GR).**
| source change | numbering effect | code |
|---|---|---|
| `int d = 0; (void)d;` | +1 class-4 slot at function read | same |
| `int d = a + b; (void)d;` | +1 class 3, +1 class 4 | same |
| `(void)(a + b);` | class-3 allocation, no new slot | same |
| empty block, label, empty forced-inline call | none | same |
| inlined call with a parameter | class 4 -1, class 5 +1 | same |
| any dead construct (17 tried) | no class 15 | same (4 of them changed code) |
| live then folded (`r += (a*3+b) - (a*3+b);` ...) | class 3 only, folded before the hash build | same |
| `if (a != a) r = b;` | +1 class 15 | DIFFERENT |
| a store written in another address form (`*(M[0] + 2) = ...` for `M[0][2] = ...`) | more hash entries | same |
| order of independent field copies in an inlined copy helper | permutes the field parts' numbers | same |

**Inverse, as built.** `rcnum ADDR [--src F] sets|try|at [--fn NAME]`: marks a block of dead locals,
records allocations and every sorted operand list once, then replays the pools for every block size and prints the
distinct outcomes (which lists change order); `try` compiles one size per outcome. First use: MovieImpl::Advance,
1,025 locals (the blind sweep tried multiples of 8 up to 1,024), then the address form (27 -> 9 rows) and the copy
helper's natural order (9 -> 1): matched.

## 14. Inline expansion: where an inlined helper's return value goes (part 1, 2026-12-22)

Own reading of `CanMoveReturnExpr` (10192620; arguments: the inlinee's return tuple, the point it sits at, the
consuming tuple in the caller). It answers "may the returned expression be moved straight into the caller's
consuming expression, so that no result variable is needed". By the kind of the returned operand:
- constant / address-like kinds (operand kinds 7, 8, 3, 4): always yes;
- under debug code generation: no for everything else;
- a plain variable (kind 2): yes unless that variable is written between the return point and the consumer; when the
  consumer is itself inside a larger expression tree, also unless it is written between the consumer and the root
  of that tree;
- an expression result (kind 1) that has a defining tree: yes unless the tree cannot be moved at all, or one of its
  inputs is written between the return point and the consumer (and, as above, up to the root of the consuming
  tree);
- anything else (a memory operand used directly, kind 6): no.
When the answer is no the inliner falls back to the caller's own assignment target or to a fresh result variable
(`UseCallDst`, `CleanupInlinee`: not read by me yet; order per Codex #3681, static reading: CanMoveReturnExpr ->
UseCallDst -> result symbol -> CanAvoidTempCopy).

What it means for reading bytes back: when the move succeeds the helper boundary is gone and a flat expression is
the same program. When it fails there is a named result value, which a flat source can also write as a variable.
Measured 2026-12-22 on 115 matched functions (truth against reader candidate at the boundary after inline
expansion): "truth has more variable assignments" is in 45 % of the functions the reader reproduces exactly and 58 %
of those it does not, so these temporaries do not separate failures from successes. What separates them there is
control-flow shape: truth has more branch-if-equal (2 % / 25 %) and more jumps (4 % / 25 %), the candidate more
branch-if-not-equal (2 % / 22 %) and more return tuples (7 % / 22 %): if-bodies with one exit against inverted
tests with early returns.

## 15. Sending an edge past a repeated test (2026-12-22)

Routines: `GoptConstantFoldCompareBlk` (101119f0) -> `GoptRedirectConstantCompareJump` (10162520), helper
`GoptSideEffectsInRange` (101122e0). Read by agent 2 from the decompile and, independently, by Codex; P = confirmed
by a compiled probe (`thrprobe.py`, /O2 /GS- /MD /EHsc /GR), U = read only.

What it does: when a block ends in a test whose outcome the incoming path has already decided, that incoming
edge is sent straight to the decided target. If every incoming edge is decided, the later test is gone from the
function; the bytes then hold a jump from inside the first region to a point behind the second one.

- P  The fact comes from the predecessor's own branch, or from a branch above it that is reached over a chain of
     blocks with a single predecessor each.
- P  Same operands (also swapped) and an equal or the inverse condition. U: conditions that are merely implied
     (x == 0 deciding x < 5) were not checked and are not offered by the reader.
- P  Nothing may lie between the edge and the later test: a shared block holding a call or a store stops it.
- P  A value in a register variable survives calls and stores and dies only at a new definition.
- P  A value held in memory dies at any call or store, also a store to another field or to a global of another
     type.
- P  An address-taken local dies at a call, not at a store to a global (the reader treats it the strict way).
- P  The first compare MAY read memory directly (Codex's static read said no; probe "mem" and 0x141b0bf50
     thread with memory compares).
- U  The compare must stand directly in front of its branch; both tests in the same loop; at most 10 jumps are
     followed; one copy may be passed on the way.

Inverse in the reader (v13): site kind `rethread`, key = instruction index of the later test's compare. Flipped:
the test is put back on all edges the compiler sent past it (the later block is split in front of its compare
when it holds statements). Not flipped: the early-return form. 16 functions / 20 sites in the seven samples.
The same bytes come from `if (!p) return false;` inside the first block, so both stay alternatives.

Also confirmed by probe: the compiler merges identical tails of two paths (probe "tailcall"), so printing a
shared tail twice is a grounded inverse for the "shared tail" gotos. Not built yet.

## 16. Forward rules confirmed by compiled probes only (compiler routine not read yet)

Agent 5, 2026-12-22, one flag set (/O2 /GS- /MD /EHsc /GR). These are observations of the real compiler's output,
not readings of its code; each needs its routine found before it counts as understood.

- `v - C` with C > 0: `add r, -C` when v is a variable (named local or parameter), `sub r, C` when v is an
  expression temporary. Pointer arithmetic and the compiler's own range tests use `sub` either way. This replaces
  my earlier "context effect" note.
- `x = A; if (c) x = K;` with K a 32 / 64-bit constant becomes a conditional move; the if / else form and `?:`
  keep a branch over `mov r, K`.
- signed division by 2^k: `cdq; sub eax, edx; sar eax, 1` for k = 1, otherwise `cdq; and edx, 2^k - 1; add; sar k`.
- register choice follows source statement order through liveness: a global loaded before a parameter dereference
  cannot take the parameter's register (still in use) and gets the next volatile register; loaded after the
  dereference it takes the freed parameter register.
- 13 probe shapes x both source orders of two independent loads: 7 shapes give identical bytes for both orders.
  With both values kept across a call the instruction order follows the source; a global and a dereferenced
  parameter keep their registers in both orders (global rdi, dereferenced value rbx), two globals swap registers
  with the order. Section 6's tie rule (equal priority: first appearance first) predicts a swap in both cases, so
  one of its inputs is not what I assumed there. OPEN until the decision record is dumped for these shapes.

## 17. One-block lifetimes: the priority decides, not a class and not a tie (records, 2026-12-22)

Measured with `rcncol` (the allocator's own lifetime records) on 6 one-function probes, flag set
`/O2 /GS- /MD /EHsc /GR` (agent 6, Part 0); 4 probes replayed by me, 14 records.

- For an integer lifetime that lives in one block the priority is `K - (end - start)`: K = tuple count of the
  function at NColor entry, start / end = first definition and last use in tuple numbers. All 14 records equal it.
- Processing order = priority descending, ties by lifetime index ascending (one tie in the records, taken in
  index order). The first callee-saved request gets rbx, the next rdi.
- Two globals loaded one after the other and added (S12): both end at the add, so the LATER load is one tuple
  shorter: 11 against 10 in both source orders. It is processed first and gets rbx; swapping the two source
  statements swaps the registers.
- A global and a dereferenced parameter combined as `a * 3 + b` (S2): the compiler reuses the register of `a` as
  the accumulator of the result, so `a` lives to the return while `b` ends at the lea: 15 / 11 and 14 / 12, `b`
  gets rbx in both source orders. With `b * 3 + a` the roles turn round: the value that is NOT the accumulator
  gets rbx in both orders.
- Refuted: "a global load goes into a later class than a dereference" (peer hypothesis; a hook on
  `NColUsesOnlyConsts` shows it answers 0 for every definition it is asked about, the global loads included, and
  all these lifetimes are in the same class) and my own "the two priorities tie and the lifetime index decides"
  (section 6: the priorities were never equal; the missing input was the end of the lifetime).
- Inverse (read from the bytes): among the integer values of one block that are kept across a call, rbx marks the
  shortest lifetime. With a common last use, rbx = the value loaded last. With different last uses the registers
  say which value the result is accumulated in (the one in the later register).
- Not covered: lifetimes over several blocks (weighted use counts), float lifetimes, lifetimes whose preferred
  register is not the return register.

## 18. Constant add / subtract: `lea d,[s+C]`, `add r,-C`, `sub r,C` (2026-12-22; pinned on firing records and instruction-list snapshots)

Instruments: `rcfire` (which routines act on a probe; `--prim A,B` = who calls a primitive) and
`rcil --at ROUTINE:enter|leave --defs --brief --name X` (the compiler's instruction list at any routine;
`'` marks a symbol with a definition link). Probes: scratch pa.cpp, pb.cpp, b1.cpp, b4.cpp (16 one-line functions).

Five actors shape this one source operation, in pass order. Each was seen firing:
1. GlobalOptimize: a subtraction of a constant can leave the optimizer as an addition of the negated constant
   (seen: `v -= 5` in a loop, `*p - 5`); `v - 5` on a parameter arrived at the address pass still as a subtraction.
   Which routine and when: NOT pinned (OptBuildTree rewrote sub to add and OptFinalPeeps add to sub on every probe).
2. `AddrModes` 10062620 -> `BuildAddr` 10062950, called from `dop2_PreLowerGlobalOpts` before `Lower`. READ, below.
3. Late machine peepholes (AFTER register allocation, section 19): `PpSsaTryRemoveMOV` -> `PpSsaCanRewrite` ->
   `PpSsaRewriteByLea` turned `sub eax,5 ; mov ecx,eax` into `lea ecx,[rax-5]` for a call result (`g(k() - 5)`).
   READ, section 19.1.
4. `PpSsaAddImmed`, same late pass: folds an add of a constant into its uses: `int x = *p - 5; h(x); return x;` ends
   as the load kept in rbx and TWO `lea r,[rbx-5]`. READ, section 19.2.
   Probes of 2026-12-23 (an1.cpp, an2.cpp, /O2), which spelling gives which form: `x - 3` and `x + -3` never differ. A place reached through a
   pointer parameter: always `add [m], -3`. A field of a named local object, however it is reached (directly, inlined member function, copy of
   its address, reference): always `sub [m], 3`. A NAMED difference `n = x.len - 2` that is stored back and read again: `add r, -2` and
   later uses as `lea r,[n+3]`; `x.len -= 2; h(x.len + 3)`: `sub r, 2`. Not explained: `add dword ptr [rbp-8], -3` on a frame object
   (0x141b11d20).
5. `LoFinalLower` (before the late peepholes) prints `lea r,[r+d]` (same register, no index) as `add r,d` and keeps
   the sign: this is where `add r,-C` comes from (provenance record: lea -> add under LoFinalLower). The routine
   inside LoFinalLower is not read.

Symbols at this stage (seen on the snapshots, used by `BuildAddr`): every expression result is a temporary whose
symbol has a DEFINITION LINK (symbol +0x18 = the one tuple that defines it). User variables (parameters, locals,
globals read by name) are symbols WITHOUT one; a local is assigned by a separate copy tuple from the expression
temporary. A named local that the optimizer forwards into its use is gone by then (`int t = a*b; g(t-5)` = `g(a*b-5)`);
a local assigned from a call stays (`int v = k(); g(v-5)`: copy from the call's result temporary).
Who sets the link: not read.

`AddrModes` as read:
- Forward walk: an 8-byte data-address operand of any instruction other than a plain copy is first loaded into a
  temporary by its own copy tuple.
- Backward walk over the instructions; per instruction, `BuildAddr` is tried for (a) a memory destination whose base
  register has a definition link, (b) the instruction itself when its result is a register leaf of an integer or
  pointer class of 4 or 8 bytes, (c) the first and the second source when they are memory operands like (a).
`BuildAddr` as read (state: base, index, scale, 64-bit displacement; a "slot" selector that starts at the base):
- It folds the tuple it is looking at into the state, then moves on to the DEFINITION of the current slot's register
  and repeats. It only moves through definition links, so a named variable ends the chase; so does a volatile
  operand, a definition of another operand size, or a definition already visited.
- Foldable tuples: a copy (of a register or symbol: taken over; of a constant: into the displacement); an addition
  (register + constant: displacement; register + register: base + index when the index is free; a data address as
  base, one at most); a subtraction of a constant; a multiplication by 1, 2, 4 or 8 and a left shift by 1, 2 or 3
  (the scale, only while the scale is still 1). A folded tuple is removed from the list, unless it is the instruction
  itself. Memory operands of a folded tuple are loaded into temporaries first.
- Any other tuple closes the slot and the selector goes to the other slot.
- Nothing folded: the instruction is left alone.
- Result for case (b) with one register and a displacement other than 0:
  `lea` when (the destination's symbol has no definition link OR the base's symbol has none) AND base and
  destination are not the same symbol; otherwise a two-operand `add` (displacement > 0) or `sub` (displacement < 0)
  with the positive constant. Displacement 0: a plain move.
- Other shapes (base + index, index * scale, data address) leave through a jump table: NOT read.

Checked on the records (address pass in -> out -> emitted):
| source | at the address pass | emitted |
|---|---|---|
| `g(v - 5)`, v parameter | sub v,5 -> lea [v-5] | `add ecx,-5` |
| `v -= 5; g(v)` | same as above (the new value is a temporary) | `add ecx,-5` |
| `g(G - 5)`, G global | lea [G-5], G loaded by the allocator stage | `mov ecx,G ; add ecx,-5` |
| `int v = k(); g(v - 5)` | lea [v-5] (v has no link) | `lea ecx,[rax-5]` |
| `g(k() - 5)` | sub t,5 (both temporaries) | `lea ecx,[rax-5]` (actor 3) |
| `g(*p - 5)` | load to a temporary + sub t,5 | `mov ecx,[rcx] ; sub ecx,5` |
| `int t = a*b; g(t - 5)` and `g(a*b - 5)` | sub t,5 | `imul ecx,edx ; sub ecx,5` |
| `while (v > 100) { h(v); v -= 5; }` | add v,-5 -> sub v,5 (same symbol) | `sub ebx,5` |
| `int x = *p - 5; h(x); return x;` | sub t,5 ; copy to x | load in rbx, `lea ecx,[rbx-5]`, `lea eax,[rbx-5]` (actor 4) |

Inverse (reader), as far as it is exact today:
- `add r,-C` (two-address, negative immediate): an address-pass lea whose base and result got one register. The
  left operand was a symbol without definition link: a parameter, a global, a local that survived (several uses, or
  assigned from a call), NOT an inline expression. (Actors 3 and 4 never make it: they run after the lea -> add
  step and their lea has two different registers by construction.)
- `sub r,C` right after the instruction that computed r: both sides were temporaries (an inline expression, or a
  single-use local), or the statement is `v -= C` on a variable that keeps its symbol (loop-carried).
- `lea d,[s-C]` alone says nothing: actors 2, 3 and 4 all make it. With s = a call result in rax it is
  `k() - C` written inline OR through a local; the two are the same bytes.
- Two `lea` with the same base and displacement = one source value with exactly two register uses (actor 4), not two
  expressions. Three or more uses, a store of the value or a compare of it: `sub r,C` stays and the uses are moves.

Refuted on the way (each was written down as the explanation before): the probe rule "variable against temporary"
without the exceptions; the signedness note G078 (it is actor 1, a rewrite inside the optimizer, not the choice of the
instruction); `PpSsaALUToLea` / `PpSsaIsAGUOperationCandidate` as the gate (it did not fire on any probe); my guess
that `add -C` against `sub C` tells `int v = k(); g(v-5)` from `g(k()-5)` (both emit the same lea).
Method that held: (1) firing record first, (2) read the routine that fired, (3) snapshot before / after on a probe
for each branch. A code reading or a probe alone was wrong four times on this one pattern.

## 19. Late machine peepholes: `LateGlobalOptimize` -> `SsaPeeps` -> `SsaPeepIterations` (2026-12-22)

Where: after register allocation and after `LoFinalLower` (provenance record, `rcprov --stack 6`: the rewrites
below carry the stack `... < SsaPeepIterations < SsaPeeps < LateGlobalOptimize`). Operands are physical registers
here. `SsaPeeps` 1007ce80 = containing blocks, `SsaPeepIterations`, `PpSsaCombineStores`, `CleanSsa`,
`PpSsaDeadStores`. The same dispatcher also serves the `Peeps` pass before allocation (not checked which routines
fire there on real code).

`SsaPeepIterations` 10076bf0 as read (the integer part): at most 4 rounds over all instructions, a further round only
when the previous one changed something. Per instruction, by opcode, the first routine that reports a change ends
the instruction's turn:
- every opcode first: `PpSsaForwardHighZero`; sign / zero extensions also `PpSsaSignZeroExtendProp`.
- mov: `PpSsaMov`, `PpSsaMovIndir`, (register stored to memory: `PpSsaFoldMemOpEq`), `PpSsaTryRemoveMOV`,
  `PpSsaMoveUseUp`, `PpSsaMovMinusOne`, `PpSsaMovZero`, `PpSsaALUToLea`, `PpSsaSwapMovs`.
- add: `PpSsaAddReg`, then the group below. sub, inc, dec: the group: `PpSsaAddImmed`, `PpSsaALUToLea`,
  `PpSsaMovAddToLea`, (sub only) `PpSsaSubToCmp`, `PpSsaRetargetAddImmed`, `PpSsaHoistAddImmed`.
- lea: `PpSsaLea`, `PpSsaTryRewriteLea`, `PpSsaSplitComplexLea`, `PpSsaRetargetAddImmed`, `PpSsaHoistAddImmed`.
- cmp: `PpSsaCmp`, `PpSsaExtraCompare`, `PpSsaLengthenCompare`. test: `PpSsaTest`, `PpSsaSrcTest`,
  `PpSsaExtraCompare`. shl: `PpSsaShl`, `PpSsaFoldShl`. sar: `PpSsaSar`. xor: `PpSsaXOR`.
- extensions: `PpSsaMov`, `PpSsaMovzxd`, `PpSsaMoveUseUp`, `PpSsaTryRemoveMOV`, `PpSsaMOVZX`, `PpSsaSignExtend`,
  `PpSsaTrySignExtendA`, `PpSsaExtendByteToWord`.
- first round only: the load / store forwarding block (`PpSsaIndirLoad`, `PpSsaIndirStore`, `PpSsaRegCopy`).
Read so far: 19.1 and 19.2. All others: NOT read (about 35 integer routines; this list is the reading order for the
last decision level before emission).

### 19.1 Copy retargeting: `PpSsaTryRemoveMOV` 10077f70, `PpSsaCanRewrite` 10078f20, `PpSsaRewriteByLea` 100e7fc0

At a register-to-register move `mov D,S` (one destination):
- S and D are the same register (after allocation): a plain copy of equal size is deleted and its uses read the
  source's definition.
- Otherwise the compiler tries to make the instruction that DEFINES S write D directly. Conditions: the definition is
  a machine instruction in the same block; the value has exactly one use (this move); D is neither used nor defined
  between the definition and the move; some opcodes are excluded by a table (fixed-register results such as a call).
  - defining instruction not two-address (mov, lea, extensions ...): its destination becomes D.
  - two-address: the same question is asked again for the tied source (recursion down the chain). For a commutative
    opcode the other source is tried too and the sources are swapped when that one can live in D.
  - when the chain stops (the tied source is fixed, has other uses, sits in another block ...): `add r,C`,
    `add r,r2`, `sub r,C`, `inc`, `dec` whose flags are unused are rewritten to `lea D,[r+C]` / `lea D,[r2+r]`
    (`PpSsaRewriteByLea`: constant must fit 32 bits; operands narrower than 8 bytes are widened to 8 for the address,
    the result is at least 4 bytes; for register + register the SECOND source is the base and the tied one the
    index). Anything else: nothing happens, the move stays.
  The move itself becomes `mov D,D` and is deleted in the next round.
Checked on probes (scratch pc.cpp): `g(k() - 5)` -> `lea ecx,[rax-5]`; `g(*p - 5)` -> `mov ecx,[rcx] ; sub ecx,5`;
`g(k() + a)` and `g(a + k())` -> both `lea ecx,[rbx+rax]`; `g(b + *p)` and `g(*p + b)` -> both
`mov ecx,[rcx] ; add ecx,edx`.
Inverse:
- A single-use value that ends in a fixed register (argument, return value) is computed in that register whenever
  the chain allows: the register of such a temporary says nothing about the allocator's order (it never competed).
- `lea D,[r+C]` / `lea D,[r2+r]` in front of a call or return with r a call result (rax), a callee-saved variable
  or a value used again later: the plain expression `r + C` / `r + r2`; the lea is this routine, not a source form.
- Operand order of a commutative operation is NOT recoverable at these places (both orders give the same bytes):
  the reader must not spend candidates on it.

### 19.2 Constant forwarding: `PpSsaAddImmed` 1007f040

Entry: add, sub, inc, dec (byte-sized add / sub with a register destination: left alone).
1. Form of the instruction itself:
   - `add r,128` with unused flags becomes `sub r,-128`; `sub r,128` becomes `add r,-128` (the constant then fits one
     byte).
   - carry and overflow flags unused: `add r,1` -> `inc`, `add r,-1` -> `dec`, `sub r,1` -> `dec`, `sub r,-1` -> `inc`
     (also the all-ones constant of the operand size).
2. Forwarding into the uses. For `r = r + C` (destination and source the same register, flags unused): when EVERY use
   of the result is one of
   - base or index of a memory operand (the displacement takes C, or C shifted by the scale),
   - another `add / sub / inc / dec` of a constant on the same register with unused flags (the constants are merged),
   - a register-to-register `mov` of 4 or 8 bytes, at most TWO of them (each becomes `lea x,[r+C]`),
   and every new displacement fits 32 bits, then all uses are rewritten and the add is deleted: r keeps the value
   from before the addition. One use of any other kind (a store of the value, a compare, a third move, a call
   argument that is not a plain move ...) and nothing is forwarded.
Checked on probes (pc.cpp): two uses -> load in rbx and two `lea r,[rbx-5]`; three uses -> `sub ebx,5` and three
moves; a store of the value or a compare of it -> `sub ebx,5`; `+128` with four uses -> `sub ebx,-128`; `+1` ->
`inc ebx`; `-1` -> `dec ebx`.
Inverse:
- `sub r,-128` = `+ 128` and `add r,-128` = `- 128` in the source (never a negative constant written by the
  programmer); `inc` / `dec` = `+ 1` / `- 1` (or `++` / `--`); these are canonical, no candidates needed.
- An add of a constant is emitted at its USES, also across a call: `int t = x + 1; foo(); use(t);` and
  `foo(); int t = x + 1; use(t);` are the same bytes (`mov ebx,ecx ; call foo ; lea ecx,[rbx+1]`; probe pd.cpp).
  Where `t = x + C` stood relative to a call is not recoverable when t has at most two register uses: no candidates.
  (`x = f(x)` against a fresh `y = f(x)`: also the same bytes.)
- `[r+d]` memory operands after a pointer adjustment by a constant: the adjustment is folded into d; the register
  keeps the unadjusted pointer. `p += 4; ... p[1]` and `p[5]` on the old p give the same operand: one source value,
  the reader may print either.

## 20. Correlated compares: when a second compare of the same value survives (flow level)

Found with the provenance diff (rcprov) on game function 0x14019b1c0: the true source and the reader's candidate
differ in which routine redirects a jump. Method: firing record -> routines read -> probes (pf.cpp, pg.cpp, 11
functions).

### 20.1 Optimizer level: `GoptConstantFoldCompareBlk` (101119f0) -> `GoptRedirectConstantCompareJump` (10162520)

Read in full (2026-12-23; the earlier text of this section had the two blocks the wrong way round: the routine is called for
the block P that was just handled and looks at P's SUCCESSORS).

- Called at the end of the block visit of sweep 1 (`GoptOptimizeBlock`, with value propagation) when the function flag is set,
  and once before the sweeps from `GoptQuickConstantFoldCompare` (without propagation).
- P's own compare counts when P ends with a conditional branch fed by the generic compare, without a memory operand and without
  side effects between the two. All ways out of P up to a per-function limit are tried; the fall-through way is left out only when
  optimizing for size.
- On each way: up to 10 unconditional jumps are followed; pseudo instructions and ONE copy in front are passed; then the first
  real instruction of the successor S must be a compare whose flag feeds a branch, without side effects. S must come later in
  depth-first order and must not lie in a loop P is not in (leaving a loop is allowed).
- The outcome is known when a trial compare at the end of P has two constant operands (with propagation: the value table at P's
  end, which also holds "this variable equals C" behind an equality branch), or when P's own compare has the same operand leaves
  (straight or swapped) and the same or the reverse relation. NOT known: relations that follow from another relation, and
  compares of blocks further back (only their equalities, as values).
- A copy in front of S's compare is looked through unless its target is live later.
- Then the way P -> S is led to S's taken target or its fall-through; the copy in front is made again on the way.

### 20.2 Machine level, after register allocation: `FgDoLateFlowOptsOnce` -> `FgCompareMerge` (100b4910), `FgFixJccToJcc` (100b4240)

Read in full: both routines, `FgCompareMergeHelper`, `FgAreSameCompare`, `FgFindCompare` (not the out-of-line
fragments for string compares and for opcodes above 0x5bb).

`FgCompareMerge(C1, B1)`, C1 a flag-setting instruction and B1 the branch that uses it:
- C1's operands must not be changed between C1 and B1.
- Part A, taken edge: the first instruction at B1's target is a flag-setting instruction C2 that matches C1
  instruction for instruction (physical registers, memory operands). Then B1 is retargeted to a label right after
  C2. C2 stays for its other predecessors.
  Swapped operands also match: same opcode and operand size, sources exchanged. For opcodes other than `cmp` at
  once. For `cmp` only when B1 directly follows C1, nothing else reads C1's flags (not the instruction after B1,
  not the first one at the target) and B1's condition has a reverse: then C1's sources are swapped and B1's
  condition is reversed IN PLACE.
- Part B, fall-through: the next flag-setting instruction on the fall-through path is looked up (instructions that
  do not set flags and conditional branches are passed over; a live label, a jump, a return or a switch ends the
  search). When it matches C1 and C1's operands are unchanged up to it, it is deleted; its conditional branch is
  removed when it can no longer be taken.

`FgFixJccToJcc(B1)`: the first instruction at B1's target is a conditional branch B2 (so it reads the same flags).
- B1's condition excludes B2's (table TupCCExclude): B1 goes to the label right after B2.
- B1's condition implies B2's (table TupCCChain): B1 goes to B2's target; repeated through at most 4 branches.
- The same (branch, target) pair is not redirected twice in a row.

Firing record: probes q1..q4 and the true source of 0x14019b1c0: the first branch carries
`FgCompareMerge` then `FgFixJccToJcc`, the second test carries the label insert of `FgCompareMerge`.

### 20.3 Probes (default flags)

| source | bytes |
|---|---|
| q1 inline helper `H(o->form, 42)` twice (byte parameter) | `mov rax,[rcx+224]` `test rax,rax` `je X` `cmp byte [rax+26],42` `je B` `test rax,rax` `je X` `cmp byte [rax+26],55` `jne X` |
| q2 same, int parameter | same as q1 |
| q3 two locals `f1 = o->form`, `f2 = o->form` | same as q1 |
| q4 `o->form` written four times | same as q1 |
| q5 ONE local `f = o->form` for both tests | `test rax,rax` `je X` `movzx eax, byte [rax+26]` `cmp al,42` `je B` `cmp al,55` `jne X` |
| q6 one local passed to the helper twice | same as q5 |
| p1..p5 parameter `p` tested twice (helper, nested ifs, short circuit, gotos) | all as q5 |

### 20.4 Inverse

- A compare C2 whose outcome is already fixed by a dominating compare C1 on the same register (same operands, not
  redefined in between) survives only when the two compares were on DIFFERENT values while the optimizer ran (20.1
  needs equal leaves). The register is one because the two evaluations were shared afterwards. Source: the tested
  value is evaluated a second time at C2: the same memory read again (`o->form` written again, a second local
  loaded from it, or an inlined helper called twice with the same argument expression). Determined by the bytes,
  no trial needed.
- One local for both tests gives ONE test, and the loads behind it are shared (`movzx` once, two register
  compares). So a shared load after two tests of one register means one local; two memory compares
  (`cmp byte [r+26],42` ... `cmp byte [r+26],55`) mean two evaluations of the base.
- Whether the source's first jump went to the final target or into the second test (short circuit
  `(a && x) || (a && y)`) is not recoverable: 20.2 makes both the same bytes.
- Swapped `cmp`: where part A matched with swapped operands, the first compare shows the SECOND compare's operand
  order; its source order is not recoverable there.
- Reader today: writes the redundant test on the same local; 20.1 then removes it and the rows differ. Site to
  add: `recmp` (determined): at a redundant compare, re-read the value's memory source into a second local and
  use that for the compare and the accesses that follow it.

## 21. Inline expansion: what an expanded helper looks like in the instruction list (part 2, 2026-12-22)

Why this is the next section: measured with the compiler's own `InlineInlinee` / `ActualsToFormals` under the tracer on
the true sources of pools t42c / t42d / t42e (399 with a true source; scratch inl_scan.py, runs/inlscan.jsonl), the
reader (v14e) reproduces 157 of 214 functions whose true source has NO inline expansion (73 %; by pool 86 / 60 / 52 %),
28 of 66 with one or two expansions (42 %; 93 / 11 / 0 %) and 13 of 119 with three or more (11 %; 20 / 25 / 3 %). 144
of the 201 failures (72 %) have inline expansion in the true source; its share grows with size (21 / 48 / 77 %).

Routines read: `InlineInlinee` (100ba7b0, the driver; to the splice of the body, about 330 of 424 decompiled lines),
`BuildArgMap` (100b9e10; the memory-operand case is garbled in the decompile and was settled by probe), `RewriteFormals`
/ `RewriteFormal` (100b99e0 / 100b9ac0), `ActualsToFormals` (10060930; the copy case, first 150 lines). NOT read:
`ExamineInlinee`, `UseCallDst`, `CleanupInlinee`, `CanAvoidTempCopy`, `SubstituteReturnExpr`, `MoveExpr`, `MoveBlkends`,
and the choice of which calls are expanded (`GetInlineCandidates`, `ShouldInlineCallTuple`, `ShouldInlineInlinee`).

Order of work in `InlineInlinee` (call tuple, inlinee body): the inlinee's symbol table is merged into the caller's;
the argument map is built (per argument: the argument tuple, the formal's symbol, a "substitutable actual" or none);
the body is examined (number of returns, the single return tuple); for every formal with a substitutable actual each
use in the body is replaced by a copy of the actual (`RewriteFormals`; a narrower formal gets a part symbol of the
actual, a constant is retyped, an address-of use becomes the address of the actual's symbol); `ActualsToFormals` turns
the other argument tuples into assignments; the return value is wired (below); `CleanupInlinee`; two marker pragmas
(opcodes mapped from 0x5a3 and 0x5a4) are put around the spliced body and the inlinee's leading tuples are dropped.

Parameters. Conditions read in `BuildArgMap` for "substitutable": argument and formal types compatible; the formal has
no wider or float / non-float overlay; two flag bits of the formal's symbol are clear (+0x31 bit 0, +9 bit 2; what sets
them is not read, the probes below cover "written" and "read more than once for an expression"); the actual is not
written between its evaluation and the call (`KilledBetween` / `MovingTreeKilledBetween`); under debug code generation
only plain leaves. Probes (instruction list at GlobalOptimize:enter, scratch ph.cpp):

| call | the formal inside the helper | what the list holds |
|---|---|---|
| `h(v)`, v a variable | only read (once or twice; also a narrower formal type) | substituted: the helper reads `v` itself (a `char` formal reads the low byte of `v`) |
| `h(o->a)`, `h(v + 1)` | read once | substituted: the expression sits at the use, no variable |
| `h(o->a)`, `h(v + 1)` | read twice | copy: `fresh local = expression` before the body, ONE evaluation |
| any actual | written in the helper | copy |

Copies are placed in right-to-left argument order (`h(u, v, w)`: the copy of `w` first). Each copy is the former
argument tuple itself, re-opcoded from 0x50d to 0x510 (0x525 for a struct), moved to the expansion point; its
destination is a NEW symbol made for this expansion (front-end record created in `ActualsToFormals`, symbol kind 4).

Return value. One return and `CanMoveReturnExpr` (section 14) holds: the returned expression is the value; when the
consumer cannot take it directly (`CanAvoidTempCopy`, not read; probe: the consumer is a call argument) an assignment
`fresh local = expression` (0x510, or the struct copy 0x525) is made at the call's position and the expression's tree is
moved there. More than one return, or not movable: the result variable is the caller's own destination when the call's
value is assigned to a variable (`UseCallDst`, not read; probe `int r = h(..)`: the list assigns `r` directly),
otherwise a fresh local; every return of the helper becomes `result = value` and a jump to the end of the expansion
(opcode 0x547 with the end label); the helper's blocks keep their own order and branch senses.

What it means for reading bytes back. A flat source gives the same list when it writes an expanded call as a block:
the copies of the written / multiply-read parameters right-to-left, then the body with every return as an assignment to
ONE result variable followed by a jump to the end. Within one expansion an argument expression is evaluated once (the
copy) or sits at its single use; two expansions with the same argument expression evaluate it twice (section 20).
Not checked: whether the marker pragmas, the fresh symbols' kind or their position in the symbol table change anything
in the generated code. The round trip "instruction list of the true source printed as flat C, compiled again" decides
that and is the next experiment.

## 22. The instruction list at optimizer entry (IL0) and the block order the setup phase gives it

IL0 = the tuple list at `GlobalOptimize:enter`. Tool: `rcil0` (capture with symbols, `Stmts` = the
statements with expression trees folded, `diff` / `census` / `table` = true source against the reader's candidate).
Dictionary (opcodes, type classes, relation codes, the inversion-parity bit 0x20, front-end shapes): checkpoint 15f.

### 22.1 Order of work in `dop2_InitialOptsAndSetup` (read; call order only)
GS / partial-inline / global-ctor pre-passes, `RdrUntangleExpressions` per instruction (one mode only), `Inline`,
a minimal flow graph for `StackPack::DetectCantPack`, EH and SEH setup (`RgnCreateRegionTree`,
`ComputeAddressTaken`, `EhStateNumbering` ...), warnings, `MscFixGotoLinenumber`, run-time checks, then under
optimization: `FgSimpleFoldCmps`, `FgBuildFlowGraph`, `ItfBuildInterference`, `MscRemoveDeadArguments`,
`FgEliminateTailRecursions`, `RefCounting::FillRefInstrs`, **`FgDFOReorderLoopRecogEx(func, 1, 0)`**,
`MscRemoveAcyclicScopeEntryKills`, `MdmFlagUnsafeForStackPackParams`, `SymGarbageCollection`.

### 22.2 What the front end hands over (probe, capture at `dop2_InitialOptsAndSetup:enter`)
`if (X) goto L;` arrives as a branch on NOT X over a jump: `br(!X) skip; jmp pad; ... pad: jmp L'`. Every user label
has landing-pad jumps in front of it, and a `goto` is followed by dead jumps. So the raw list is full of jump chains;
the shapes of 15f (one branch per test) exist only after 22.3.

### 22.3 `FgBuildFlowGraph` and `FgDFOReorderLoopRecogEx` (read)
`FgBuildFlowGraph`: `FgCoalesceLabels`, `FgDeleteUnusedLabels`, `FgBuildBasicBlocks`, `FgAddAllArcs`, `FgSortFlow`
(`FgSortFlow` only re-adds the arcs of a switch block: default arc, then `FgCaseArcs`).

`FgAddAllArcs` walks the blocks in layout order. For each block: (1) if it starts with a label, one arc per
referencing branch, from the branch's block to this block; (2) if the previous block can fall through, the
fall-through arc from it. A block falls through unless it ends in an unconditional jump, a switch or the exit;
after a return tuple a per-thread setting decides. `FgAddArc` PREPENDS the new arc to the source block's successor
list. Consequence: **a block's successor list is ordered by DESCENDING layout position of the target** (for one
target: fall-through arc before branch arc).

`FgDFOReorderLoopRecogEx` = `FgThreadDFOAndFreeDeadCode`, `FgChangeNextToDFOEx`, `FgNumberBlocksHelper`,
`FgFindDominatorsGraph`, `LgBuildLoopGraph`.
- `FgThreadDFOAndFreeDeadCode`: `GrInitDFOWalk`, then every block the walk did not reach is deleted with its tuples.
- `GrInitDFOWalk`: an iterative depth-first walk from the first block; successors are taken in successor-list
  order, already visited ones skipped; a block is chained when all its successors are done (post-order chain).
- `FgChangeNextToDFOEx` walks the post-order chain and puts each block at the FRONT of the new block list: the new
  layout is **reverse post-order**. Where a block's new successor in the layout is not its old one,
  `FgBreakFallThrough` runs: if the block could fall through (its last tuple is not an unconditional jump, switch,
  or a 0x528 return in kind 0x14), it gets a new jump (`FgMakeGoto`; this is the opcode 0x103 jump of 15f) in a
  split-off block, to a label made at the head of the old successor if it has none. The exit block is put back at
  the end.

**Rule in one line:** the layout becomes the reverse post-order of a depth-first walk that visits, at every block,
the successor that lies FARTHEST down the old layout first and the nearest one last. The nearest successor (for a
conditional branch: the fall-through) therefore follows its block directly; a block reached only by an
unconditional forward jump is pulled up behind that jump, ahead of everything the walk had not placed yet.

Probes (scratch il0/d4.cpp, early.py):
- structured if / else: `C: brN Le; A; jmp Lx; Le: B; Lx:` -> walk at C takes B first, then A; reverse post-order
  C, A, B, X: unchanged.
- `if (a <= 5) goto L; A; r = ext0(); goto X; L: B; r = b; X: return r;` (raw layout C, J, A, B, X with J the jump
  to L): walk at C takes A first (farther), then J -> B; post-order X, A, B, J, C; layout **C, B, A, X**: the goto's
  target block is pulled up and the two arms swap; bytes differ from the structured if / else (`jg` layout).
- `if (a <= 5) goto L; A; L: B` (A falls into B): walk at C takes A -> B first, then J (B done); layout C, J, A, B;
  J is an empty jump block between the branch and its target, removed afterwards with the branch inverted (bit 0x20
  set). Which routine removes it (inside `LgBuildLoopGraph` -> `FgFlowOpts`?) is NOT READ.
- With `return` in both arms the pulled-up block gets the 0x103 jump to the exit.

Consequences for the reader. (1) Source order of blocks is only kept where it agrees with this walk; any printed
`goto` whose target is reached by nothing else moves its target block up to the goto. (2) To keep an arm order the
candidate must make the wanted block the nearest successor: a structured `if`, or the two-jump spelling
`if (NEG) goto Lft; goto L; Lft:` (probe g_ifgoto2: one branch on the negated relation, bit clear, target L; leaves a
pragma 0x59e where `Lft` stood - effect of that pragma NOT CHECKED). (3) `FgDFOReorderLoopRecogEx` has 6 callers:
the same rule is applied again later in the pipeline (callers NOT READ).

## 23. Flow level of the setup phase and its inverse (2026-12-22, read + probed f1..f6)
"ifN" = branch with bit 0x20 of +0xf clear, "if" = set. Raw list = at `dop2_InitialOptsAndSetup:enter`.

**23.1 Raw list of each spelling** (what the front end hands over):
| source | raw list |
|---|---|
| `if (X) {A}` | `ifN(!X) e; A; e:` |
| `if (X) {A} else {B}` | `ifN(!X) l; A; goto e; l: B; e:` |
| `if (A or B) {S}` | `if(A) t; ifN(!B) e; t: S; e:` |
| `if (A and B) {S}` | `ifN(!A) e; ifN(!B) e; S; e:` |
| `!( ... )` around a test | flips the bit of that branch, no jump block |
| `if (X) goto L;` | `ifN(!X) s; goto pad; goto s; s: ... pad: goto L` (the label L gets the pad) |
| written `goto L;` | `goto pad; goto next` and a pad at L; backward goto: no pad |
| `do {S} while (X);` | `top: S; c: if(X) top; b:` ; with `and`: an extra label in front of b that is NOT merged later |
| `while (X) {S}` | `top: ifN(!X) b; S; goto top; b:` |
| `break;` | `goto b` in a block of its own |
| `while ((s, a) and b)` | s; test a; test b. `(s, a and b)` builds a 1 / 0 value first |

**23.2 FgFlowOpts** (per block b, layout successor n; after a change the walk goes back one block): all arcs to n: branch removed;
b ends in a conditional branch and n is only an unconditional jump without label and one arc of b goes behind n: FgJumpInvert
(relation inverted, bit 0x20 flipped, targets swapped); runs of label-only blocks merged (not loop heads); unused labels removed; b
merged with n when b is empty or n has no label and b is its only predecessor.
**23.3 LgBuildLoopGraph order:** LgFindLoops, LgFixupTails, LgRemoveBreakBlocks, LgZtripTest, FgFlowOpts, exit blocks, landing / sink pads.
**23.4 LgRemoveBreakBlocks1:** blocks inside the loop's layout range that do not belong to the loop go behind the tail in original
order. The tail then needs its own jump back, so the loop's last test stays apart: `ifN(!X) b; goto top (0x103); B: ...; b:`.
Inverse: a block directly behind the last jump, reached by one test inside the loop, ending in a jump / return or falling into the
place the other exits go to, was the body of that test (`if (X) { ...; break; }`); not when it is the loop's only way out.
**23.5 LgZtripTest1 (rotation):** a loop whose header ends in an exit test and whose tail jumps back: header moved in front, copy at
the tail; the copied branch is inverted, gets flag 0x80 at +0xd and a jump 0x103 to the exit. Not when LgDontDupLoopTest sees
intrinsic 0xde or op 0x555. Alias classes are given out before it, so a printed rotated loop has other classes: undo the rotation.
**23.6 0x103** = jump made by the compiler. In front of a loop exit: 23.4 / 23.5. Else: the block order walk put the else part first.

**23.7 Value forms of IL0:** `(T)#c` with a narrower or odd constant type, `(s8)#k * #n`, a constant test: the constant was an argument
of an inlined helper (the front end folds written ones). `(s8)(u4)x:u2`: a parameter of an inlined helper in between.
`p + (x * #1)`: subscript of a byte array; `p + (#16 * #k)`: subscript with a literal index. `((this - #0) + #c)`: member read
inside `&member[...]` in a class method. Union-access flag 0x40000 on an address sum: RdrOpField / RdrSetUnionAccess / RdrFinalCleanup;
`p->next->b`, `p[i].b`, `p->in.y` have it; `p->b`, `&p->b`, indexing, plain sums do not.
**23.8 Dictionary corrections:** 0x517 = written parentheses around a float; 0x514 = conversion (vector classes: cast intrinsics); relation
of a compare sits at +0x3c of the QUESTION and +0xf of the branch; float constants are 8-byte doubles; switch tuple 0x550: case list
+0x40, default +0x3c; intrinsic number +0x48; 0x54e behind a call = noreturn; constants among memset / memcpy arguments go through 0x50d.

## 24. Hidden state of the first list: names, scopes, evaluation order, definition numbers, arc order (2026-12-23)

Two texts can give the same statement list and still other code. What the compiler keeps beside the statements, which routine
reads it, and the spelling that sets it (probes: scratch il0 d*, g*, h*.cpp; effect measured by the round trip of 417 true sources).

**24.1 Named and nameless variables: `GoptCanCopyValue` (1010f280), asked by `GoptFindCopyValue` (1005b2e0).** In the sweeps a use
of variable S whose reaching definition is `S = V` is replaced by V. When V is a compiler temporary (symbol kind 3: a common
subexpression's temp), this is done only when S is itself a temporary or when S has NO NAME in its front-end record (record +4
is empty, automatic storage). A local of the source has a name and keeps its own copy (`S = V` stays: later a second lifetime
or a `mov r,r`); the parameter of an inlined function was bound to a fresh nameless variable (`ActualsToFormals`; symbol byte +9
bit 0) and disappears into V. So `P v = o + 7; use v twice` and `h(o + 7)` with the same body differ as soon as `o + 7` is computed
elsewhere too. Inverse: two or more uses of a shared address that have no own register / copy = parameter of an inlined
function; an own copy next to the shared value = named local.
**24.2 Arguments put in directly or copied: `BuildArgMap` (100b9e10).** A plain variable (leaf kind 2) as argument is put in for a
parameter that is only read, unless the leaf carries flag 0x100 at +0x1c = the variable's address is taken somewhere in the
text (also by a call of an inlined member function with that object, or an empty by-reference helper): then the list has
`fresh = variable`. An expression argument read once is put in; if a variable is still there with one read, the function
returned its parameter too (constructor, `return *this`). Results: `x = h(..)` assigns x at every return (`UseCallDst`).
**24.3 Scopes.** The reader hands over scope begin / end tuples 0x598 / 0x599 with the locals of each block. `ItfRepairScopes` moves
locals used outside to an outer scope; `ItfRemoveScopes` turns the rest into lists per block and puts a 0x577 "dead at entry"
in front for address-taken aggregates over 16 bytes (`StkIsScopeSensitiveLocal`); `MscRemoveAcyclicScopeEntryKills` drops those
outside loops (order of the routines and the way back: 57.1). An address-taken local lives only inside its scope: decides shared frame slots (`StackPack`), tail calls (jmp
against call + ret) and stores that may be dropped.
**24.4 Evaluation order: `MoveExpr` / `MoveExprTuple`.** A written expression is evaluated left to right. An expression moved by the
inline expansion comes out right to left (each operand's definition is put in front of the ones before it), recursively.
Inverse: operands of one statement evaluated right to left = the expression went through an inlined function.
**24.5 Definition numbers: `EnumerateDefinitions` (10052430)** numbers every variable definition in raw list order before the block
order walk; expression temporaries' ids show the same. `for (..; ..; i++)`: i++ numbered before the body; `while`: behind it.
**24.6 Arc order: `FgAddArc`, `FgChangeSink`, `FgJumpInvert`.** A new arc is put at the head of its block's successor list and of the
target's predecessor list; a retargeted arc at the head of the new target's list; arcs are made in reverse layout order, the
straight-on arc before the jump arc. Result: test of an `if` / `&&` / `||`: jump arc first. `if (R) return;` or `goto`: the jump
stood in a block of its own, FgJumpInvert re-made the straight-on arc: straight-on first. Also straight-on first: every test
right in front of a loop; there the target's predecessor list tells (this test in front of the loop's test = early exit).
Predecessors of a join: `a && b` ascending, nested ifs inner first, two early returns in descending order. A return of an
inlined function shares the join block behind it; a user label behind a closing brace makes a second, empty block.
**24.7 Pointer bit:** symbol byte +0xb bit 0x20 = declared as a pointer (bit 1: char*): read by `EnumerateDefinitions` and
`AllocateSymAliasInfoStructs` (alias classes). A pointer PARAMETER used in a compare gives an unsigned compare.
**24.8 Buckets:** the expression table's bucket is (opcode + size + sum of leaf values) mod 101, a variable's leaf value is its symbol
id: ids order the kill lists. Whether that ever changes code: not established.

## 25. What the back end changes in a statement: inverses used by the lifter (`rclow`), 2026-12-23
Own words; each rule: compiler routine, effect, what the bytes tell about the other side.

**25.1 Breakable dependencies of the scheduler (`SchmdDepIsBreakable` 100e67b0, `SchmdBreakDep` 100e5fa0, helpers
`SchmdFindAGI` 100e7070, `SchmdFindIndir` 100e7160).** A register update U (`add/sub r,C`, `inc`, `dec`, `lea r,[s+C]`, flags
not read, r not rsp) and a memory access M with r as base or index may trade places. U stood first and M overtakes it: M's
displacement grows by C. M stood first and U overtakes it: M's displacement shrinks by C. So the displacement tells which of
the two stood first, never the order in the bytes. Lifter: `moved()`.
With r as INDEX the displacement changes by scale * C (`SchmdBreakDep`, case 1; missing in `moved()` until 2026-12-24 21:00, option value `dep=b`): 26 of 8,000 first texts changed, 16 closer, 4 further away, none lost.
**25.2 Constant stores merged late (`PpSsaCombineStores` 1007de40, up to 4 rounds, functions below 2,000 instructions).** Two
stores of integer constants of the same size (1, 2, 4) at neighbouring places in one block, at most 50 instructions apart,
become one store of exactly twice the size in the place of the FIRST one; two 4-byte constants only when the 8-byte value is a
sign-extended 32-bit immediate; vector stores join to 16 bytes. Inverse: axis `split`.
The place (corrected on 2026-12-24, here stood "the later one") is decided in `PpSsaBlockSIMD` 1007e0e0, search loop lines 49-88, by the length of the chain behind the store: a store whose value needs no instruction of its own (a constant)
is moved UP to the first store, so nothing between the two may write or read its place (lines 64-71); stores with a load or an operation behind them are moved DOWN to the last one, so nothing behind each earlier store may write or
read its place (lines 72-87), while their loads go up to the first load (`PpSsaInterferenceCheckChainTable` 101a3870). The search ends at an instruction of another exception state and after 50 instructions.
**25.3 A compare-exchange loop gets its own `prefetchw` (`CgiAddPrefetchWForLockCmpXchg` 101ac9a0).** It is not in the source.
**25.4 Masked merge.** `(t & m) | (v & ~m)` becomes `((t ^ v) & m) ^ v` between GlobalOptimize and Mul2Shift.
**25.5 Division by a constant (`MsSignedDivide` 10158aa0, `MsUnsignedDivide` 10194fe0; magic numbers `MsGetSignedMagic`
10157580 / 101576c0, `MsGetUnsignedMagic` 10195390 / 101954c0).** Signed: q = high half of x * M; + x when the divisor is
positive and M negative, - x in the opposite case; arithmetic shift by s; plus the sign bit of q. Unsigned: q = high half >> s,
or with a 33-bit multiplier t = high half, q = (((x - t) >> 1) + t) >> (s - 1). Remainder = x - q * C. Powers of two go to
`LoDivOrRemByPow2` 1014d5f0 in Lower. Inverse: `divisor(M, s, add, n, signed)`, checked for every divisor 3 .. 2,999 in 32 and
64 bits.
**25.6 floor / ceil under /fp:fast** are expanded: truncate, compare with 0x80000000, compare back, subtract (add) the sign
of the difference. Without /fp:fast they are calls. A float `a > b ? a : b` never becomes maxss in this compiler; maxss comes
from the intrinsic.
**25.7 Array size of `new T[n]`:** `mul`, then all ones on overflow (`cmovo`); `(n << 1) | (n >> 31)` = `rol`.
**25.8 Bit fields and `SizeOpt` 10143160 (probed for units of 1, 2, 4 bytes and bits 1, 7, 9).** Test of one bit written as
`(unit >> N) & 1` in int arithmetic, or as a mask, gives `test [m], mask` for every unit size. A real bit field, where the shifted
value is cut to a byte BEFORE the and, keeps the shift: unit 1 byte still `test byte [m], mask`; unit 2 bytes `movzx eax, byte
[m]; shr al,N; test al,1` for N < 8 (the shift is narrowed) and `movzx eax, word [m]; shr ax,N; test al,1` above; unit 4 bytes
`mov eax,[m]; shr eax,N; test al,1`. Inverse: a byte-size shift of a loaded byte in front of `test al,mask` = a 2-byte unit.
**25.9 Two-byte constants.** A 2-byte immediate is never written; the constant is put into a 32-bit register first. Upper half
clear and bit 15 set (0FF7Fh) = constant of an UNSIGNED 2-byte operation; upper half set (0FFFFFF7Fh) or a short immediate =
signed. (Sizes and classes come from the operation, not from the variable.)
**25.10 Load and test that survives.** `mov r,[m]; test r,r` instead of `cmp [m],0`: the loaded value has another reader, or
the place is volatile. `mov al,[m]; and al,1` instead of `test byte [m],1`: the and had a second reader when it was lowered.
**25.11 Which neighbouring constant stores are merged, exactly.** From each store on, `PpSsaCombineStores` looks at the FIRST
following store of the same opcode and size whose distance is below twice the size, within 50 instructions of the same block and
region: it completes the pair or ends the attempt (value no constant, same place, an access of the place in between, an 8-byte
value that is no sign-extended 32-bit immediate). Alignment plays no part. A volatile store is no candidate. **Inverse**
(`rclow.Lift.lonely`): a pair the rule would join but the bytes keep apart = volatile stores. 0.35 % of the functions; with the
whole reader 33 of 34 exact, none before.
**25.12 Statement order in front of the scheduler, read from a register** (`rclow.Lift.prior`). The allocator runs before
`Schedule`; it offers the partner of a value first (the register the value is copied to at the end of its life) and takes it when
it is free over the whole life (section 6, choice rule 1). A value that ends in `r` by `mov r,p` / `lea r,[p+c]` but lies in `p`,
while `r` is free between definition and use IN THE BYTES, was therefore defined in front of the instruction that read `r` last:
the scheduler exchanged the two. 6,000 random functions: 31 first texts changed, 27 exact against 1.

## 26. Exits and joins, for reading them backwards (2026-12-23)
**26.1 One return, copied:** `FgEarlyTailDup` 1016b3f0 copies the block that falls into the exit into each way that leads to
it. Read 2026-12-23: with the speed flag (TLS+0xdd08) only when nothing but plain jumps of the exception code (op 0x54d) goes to the
label in front of the function's exit, i.e. when all ways go through this ONE block; then the block is counted: a call, op 0x555 or the
state marker 0x58f ends it, every instruction except 0x577 counts 1 (`return constant` and `return variable` alike); at most 2 (size: 1)
and ways * instructions <= 8 (size: 4); no way may end in a switch. The last way gets the original, the others copies. So separate
epilogues for the SAME value come from ONE return statement; with a second return statement elsewhere nothing is copied here.
**26.2 Several returns, merged:** returns written separately for the same constant are merged (`FgReturnValueMerge` 1019d8f0: only with
the speed flag off, so not under /O2; later `FgTryTailMerge` 100b6d60, `FgTryCommonTailMerge` 100b4d10: also equal jcc / setcc behind different compares).
**26.3 A result variable with a value in front** (`r = 0; if (..) { ..; r = 1; } return r;`) is not the same as returns on every
way: the variable lives through the whole function and takes a register from the values computed in between. Eight functions of
one template family need exactly this form.
**26.4 Equal heads: `FgTryHeadMerge` 100b4540, `FgTryCommonHeadMerge` 100b2a00** (not under PGO mode 1). When the target of a
conditional jump has only this one way in, the starts of both arms become two dependence graphs; ready nodes that match (same
opcode, size, operands, registers) are moved up and ONE copy goes in front of the jump: in front of the compare when it does
not touch what the compare reads, else between compare and jump when it leaves the flags alone. Inverse: a statement in front of
an `if` may have stood in both arms.
**26.5 Known tests: `GoptConstantFoldCompareBlk`** leads a way on which the outcome of a later test is known past that test.
Inverse: lead it to the test again when, walking the way backwards, a comparison, a constant or a copy settles it; never for the
last test of a loop and never into the middle of a loop.
**26.6 `FgSimpleFoldCmps` 100b31b0** evaluates branches on two constants and drops jumps to the next label.
**`GoptRangeCmpFold` 10155b40** joins two ORDER tests of one variable with the same target into one unsigned test (first sweep
only). Two EQUALITY tests with constants that differ in one bit are joined elsewhere (routine not identified; the masked value
needs a variable of its own in the text).
**26.7 Tests of one variable against several constants are joined by the bit-test pass** (`btopt` 10102b70, once, behind the
sweeps of GlobalOptimize; found with `rcfork` on two probes that differ in one constant; read and probed `eq2.cpp`).
`BtIdentifyGroup` 10102c20 collects a chain of neighbouring blocks that each compare the SAME variable with a constant
(`BtCheckBlock` 10102e80: equality, order, or `v - C` compared unsigned; a conversion in front is followed), every later block
entered only from inside the group, exactly two ways out. `BTComputeSATs` 10042900 works out the set of values that lead to each
way out. `BtCodeGen` 10043d60 then tries in this order:
(1) `BtSunflowerCheck` 10044390: the set is a base plus every combination of a few bits: `((v - a) & ~bits) == 0`, one test. Two
values are enough when they differ by a power of two. If one value is missing from such a full set, it gets an equality test of
its own in front (`BtFindMissingFloret` 10042350).
(2) `BtCheckArithmeticSeries` 10043900: three or more single values at a constant distance that is a power of two: subtract,
unsigned range test, test of the low bits.
(3) `BtEstimateSplitCodeCost` 100436b0 / `BtOptimalSplit` 100436f0: a range costs 2 (one value or open end) or 3, a `bt` with a
mask costs 5 and covers 64 values; taken only when cheaper than the instructions of the group.
Which constants were written, and in which order, does not show. **Inverse** (`rclow.Lift.bitsets`): `((x + C) & ~bits) == 0` with
1..3 free bits becomes one equality test per value. 8,000 random functions: 117 first texts changed, 64 exact against 2, none
worse. Forms (2), (3) and the missing value are not inverted yet (`bt r,r`: 0.13 % of the functions).
**26.8 `FgCompareMerge` 100b4910 / `FgCompareMergeHelper` 100b4bb0** do not join different tests: they drop a second EQUAL compare
when nothing in between changes its operands, and lead the branch past it.

## 27. What the prototypes in the debug information settle (2026-12-23)
**27.1 Class returned through a hidden pointer:** bit 0 of the attribute byte of the function type record ("C++ style returned
UDT") says so for free functions as well. Counts over 411,713 procedures: member functions 5,637 small + 2,627 others with the
bit; free functions 1,866 others and 1,121 SMALL ones with it, 1,017 others without (962 of them `__m128`, returned in xmm0), 44
small without. The size rule alone gave 1,121 wrong prototypes (one argument missing).
**27.2 Size of an object whose address goes to a call:** the parameter's type gives it (`StackPack` orders the frame by size
first). What is written behind that size and never read belongs to the object as well (it was built as a derived or larger
class).

## 28. Loops, single-use values, known constants: what stays in a variable (2026-12-23)
**28.1 Loop phase** (GlobalOptimize phase 2; `rcloop` is the inverse with its probe table): `LgZtripTest1` 100496c0
copies the test in front of the loop (guard), `LoptStrengthReduce` turns the index into a moving pointer,
`LoptCalcLoopCount` 1015d1e0 / `LoptCountCalculator` 1008b4c0 give the count (limit - start [- 1 for a strict test]) / step + 1,
unsigned, and `LoptCountedLoop` 10157900 replaces an index that only its step and the test read by a count-down temporary
(`LoptMakeLoopCountTemp` 10157b50: 8 bytes when the count type has at most 4). The bytes show the type of the index: signed
4-byte -> the limit is sign-extended BEFORE the guard (`test n,n; jle`), unsigned -> `test; je` and the extension behind it,
8-byte -> no extension. 78 of 88 probe forms read back; only 1 of 73 functions of the pools became better by it: loops are not
the barrier.
**28.2 `GoptSingleUseCopyProp` 1010c770** puts a value into the expression of its only reader. The candidates (sparse set, thread
block +0xde3c) are collected ONCE, before the first run (`...RebuildCandidateList` 1009b790), and again only when the vectorizer
or the store-forwarding pass changed something. Taken: one definition, one reader, same size and offset, no aggregate, no
volatile, definition dominates the reader, not into a loop. `...Legal` 1009b880: the value may be moved over everything between
definition and reader AND over the whole tree that holds the reader, including what this tree writes; never into a QUESTION.
Consequence: a value that has a second reader or a second definition at that moment, or does not exist yet (made later by value
sharing), keeps a variable of its own for good, also when one reader is left at the end. It shows only where a rule works across
the border: `(x + 511) & 511`, `a + 4 - 1`, `cmp; setg al; test al,al`, `(x & C) | C`, `lea r,[a+b*8]; mov [r],..`,
`and al,1` for `test al,1`, `lea r,[r+r*2]` with a scaled access.
Inverse: a second reader that disappears later, `v = v ? v : v;` right behind the definition. `v = v`, `v + 0`, `v * 1`, identity
helpers and dead copies do not keep it. The same holds for a value written twice in one block (`V = E1; V = E2(V)`).
**28.3 A constant that a variable is known to hold** (assertions of `GoptFindCopyValue` 1005b2e0): on the way out of a test where
`r == C` holds, `x = C;` becomes `x = r;`, and that copy disappears when both get the same register. So one register can carry
two source variables: the tested one and, behind the join, another one. Certain when the readers behind the join take fewer
bytes than were tested; else a choice.
**28.4 Sign of an operation on bit 31:** the constant of a SIGNED 4-byte operation is a sign-extended immediate (`test / or r,
0x80000000`); the one of an UNSIGNED operation is 0x0000000080000000 and fits no immediate, which leaves `bt / bts / btc r,31`.
With a memory operand both give the immediate form.
**28.5 Width:** there is no 1-byte conditional move; a 1-byte variable is widened (`movzx r,r`) and the result has 4 bytes. The
width of the variable is what its readers use, not what the instructions write.
**28.6 Unaligned 16-byte moves** (`movups`, `movupd`, `movdqu`) come from the `loadu` / `storeu` intrinsics (and the vectorizer),
never from struct copies, which are split into moves of the member type up to 8 bytes.
**28.7 A 1- or 2-byte variable is copied with `movzx r32,r8`.** A value whose definitions are all zero extensions from n bytes
and whose readers use only n bytes is a variable of n bytes, not of 4 (`rclow.Lift.copies1`). 4,000 random functions: 214 first
texts changed, 87 exact against 15. Constants do not count as a sign (`mov eax,1` proves a 4-byte variable).
**28.8 A load kept apart from a compare of two registers** (`mov r,[m]; cmp r,r2` with no other reader of r) is a volatile read,
like the load kept apart from a compare with a constant (25.10).

## 29. Frame, arguments, returns, evaluation order: what the bytes prove (2026-12-23)
**29.1 Home cells** (`MdmFlagUnsafeForStackPackParams` 10072750, runs once in `dop2_InitialOptsAndSetup`; 20 probe forms). The
parameters are walked; one that an instruction (not an argument row 0x50d, not a struct argument 0x524) reads as a plain
symbol operand, in a block that lies on every way, is taken off the list; every parameter left is marked "unsafe" (symbol
byte +10, bit 4) and shares its home cell with nobody. So a local of at most 8 bytes goes into the home cell of the first
parameter that is read plainly on every way (`a0 + 8`, `if (a0)`, `v = a1`, `DAT = a1`), but not into the cell of one that is
only handed on or only dereferenced (`*(s8*)a0`); otherwise it goes behind the home cells of ALL parameters. Inverse: a local
further up shows parameters nobody reads (a choice, not a proof: something small may lie in front of it). Axis `np`.
What is needed on top of that for a cell to be free (`ColorStackElements` 100e1b40, read): the element fits (size and alignment) and
shares no moment of its life with what is in the cell already. Elements come in ascending size, so the 4-byte results of interlocked operations
that nobody reads (dead stores, 29.14 d) are placed in front of an 8-byte local and take the first free cell. Three cases of section 49 below depend on it.
**29.2 Parameters that are only handed on:** a later argument register is set for an unknown call while an earlier one is
untouched since the entry -> the function has that parameter (proof). The allocator takes scratch registers in the order rax rcx
rdx r8 r9 r10 r11: one taken above an untouched argument register in front of an unknown call shows a handed-on parameter
(first value of axis `np`).
**29.3 Structs that stay in the frame:** (a) a struct with ONE member whose address is taken stays in memory as a whole, also
when callee-saved registers are free; (b) a struct that is set member by member and copied whole keeps in memory what is read
back in another width; a member read in its own width is forwarded behind the optimizer and its cell never appears (then the
store of the plain value into the target is that member); (c) a small object in the local area although a home cell is free is
the end of a larger one (`ColorStackElements` gives elements of at most 8 bytes a free home cell first). Axis `under`
(cells side by side / with gaps); `rcwhole.certain` writes the copies the frame proves. "4-byte store read back as 8 bytes"
stands in 4,674 of 238,645 functions (2.0 %), 2,222 of them the pair {function address, 0} of a member-function pointer.
**29.4 Frame size:** local area and outgoing-argument area are each rounded up to 16 bytes; the highest object ends at the lowest
push offset (or 0) moved down to an entry offset of 8 mod 16.
**29.5 Struct copies** (`LoMBAssign` 10045f80, table measured): one row 0x525 up to the end of the optimizer, cut in Lower.
Sizes 1, 2, 4, 8 -> one move; alignment 1 / 2 -> 8-byte moves and one of 4, 2, 1 for the rest; 4 -> 4-byte moves; 8 -> 8-byte
moves; 16 -> movaps; 64 bytes: groups of movups / movaps. Load, store, load, store; through a local value the pieces stay in
registers. Inverse `rcwhole`.
**29.6 Arguments of calls without a prototype:** cells of the outgoing area `[rsp+0x20+8k]` written on every way behind the last call
are arguments 5 and up. A value computed for nobody but the call is certainly an argument.
**29.7 Returns:** a value made for the returns alone proves a returned value, except results of calls and of instructions with
other effects, second results of one instruction, and plain register copies when other values reach the return. All returns
of one function have one width; a narrower value is zero-extended.
**29.8 Order of evaluation** (probed, inverse `rclow.Lift.inorder`): arguments from the last to the first; an argument that is a
plain place in memory is read at the call itself, but its address and any computed argument in argument order; the vtable is
read BEFORE the arguments of a virtual call, a function pointer in memory AFTER them; of two operands the one with (more) calls
first, of two calls the left one; compares left first; a store's value before its address, but with calls on both sides the
address first; `p->n->a += g()` loads the address first. A variable keeps the load in front of the call.
**29.9 Allocator:** `NColPrioritizeCandidates` 10184d70 takes lifetimes whose type class lies outside 1..4 (floats, vectors AND
aggregates) before every integer: a scalar that is the only member of a class object gets the first free callee-saved register.
Alternative `object`.
**29.10 Constants in registers** (`CmdIdentifyImmedCandidates` 10067bc0, `CmdCanEnregImmed` 1018dac0, `GrgRewriteImmedAsReg`): every
constant operand of an allowed opcode is a candidate, not in blocks of more than 4,000 instructions. No source decision.
**29.11 Tail merge** (`FgTryTailMerge` 100b6d60, `FgTryCommonTailMerge` 100b4d10): a statement behind an if / else may have stood at the
end of both arms (alternative `tail`); at the end of a void function the continuation is `return;`.
**29.12 Copies at a join** (`PpEliminateMoves`, subsumption in the allocator): one register for `v = f(); if (v) { .. w = v; } else
w = 0; .. w ..`. The bytes show one variable; alternative `apart` gives the n-th assignment a variable of its own and writes the
copy where the ways meet (inverse of `own`).
**29.13** A call of the function itself must be printed with its own name (its addresses may live in registers over the call).
Unoptimized code: 48 of 238,645 functions. Dead register copies (15 of 810 functions) show a value that was computed twice.
**29.14 Which home cell a small local gets, for reading it backwards.** Candidates are the cells of parameters that an
instruction reads as a plain operand in a block on every way (`MdmFlagUnsafeForStackPackParams` walks the parameters and drops
those it meets; argument passing 0x50d and the entry list 0x524 do not count, a base register of an address does not either);
if none is left over, the first cell BEHIND the homes of all parameters is taken. So:
(a) a local two or more cells behind the last parameter that is read shows parameters nobody reads (`np`);
(b) a local in the cell of a parameter that is only dereferenced or handed on shows a copy of that parameter first: the `this`
of an expanded member function (`rclow.Lift.plain`);
(c) a small object at the bottom of the local area although a home cell is free is the beginning of a larger object (`small`);
(d) cells the register saves skip (`MdmUsesOneParamHomeLocation` 1008fc00: a cell counts as used when any instruction still
refers to the parameter or to a symbol that shares its cell) belong to a variable that is stored and never read: in most cases
the NAMED result of an interlocked operation, which `CgiInterlocked` leaves as a dead store. No skipped cell = the result was used
in the test directly (`rclow.nameless`, `Lift.lone`).
Exact first texts with / without: (a) 6 / 0 of 6, (b) 82 / 76 of 353, (c) 32 / 0 of 52, (d) 72 / 44 of 199.
**29.15 A jump to the last callee proves scopes.** `call f; ret` becomes `jmp f` only when no own object whose address went away
is still in scope. The bytes hold the jump and such an object: its scope ended before the call, it stood in a block of its own
(`rcread.ended`).
**29.16 A returned call has the function's return type.** `return f(..)` where only calls and constants reach the return: the
callee's value is taken in the size the function returns, no conversion (`cret`): 36 / 0 of 42 exact.
**29.17 A returned value that a test settles.** `if (v == 0) .. return v;` puts the constant there again (`xor eax,eax`). The
bytes do not set it: the function returns nothing (`Lift.tested`).

## 30. Tests whose outcome the optimizer knows (assertions), and what a surviving one says about the source (2026-12-23)
Read in full: `GdfInsertAssertions` 100c0280, `GdfInsertAssertion` 100bf0f0, `HshCompareAssertion` 10164f30,
`HshGetAssertionOpcode` 10164f90. They run in front of the first sweep and again in front of the second.
**30.1 Where an assertion is made.**
- Behind every instruction that reads or writes through a pointer: `pointer != 0`. The pointer has to be a variable of the source
  (its symbol has a front-end symbol) or such a variable plus a constant; not when the instruction itself sets the variable
  (`p = p->next`), not for an address with an index.
- Behind a compare that is directly followed by its branch: the condition on the taken way, the opposite on the other one, each
  only when the block there has no other entrance. None when an operand is a temporary with a definition of its own (the value was
  just loaded or computed for the test) and none for two constants. Float compares only in the forms that are safe for NaN.
- Also behind the compiler's own form of `__assume` (opcode 0x58d).
**30.2 Where it holds.** Assertions are expressions of the available-expression analysis: they hold where every way brings them,
and an assignment to the variable ends them. A compare asks for the assertion with its own operands when the table is built.
**30.3 Inverse.** A test in the bytes whose outcome follows from 30.1 and 30.2 for the variable in that register cannot have been a
test of that variable. Two sources give it:
1. the value was written again (`if (o->list != 0) .. if (o->list != 0)`): its operand is a temporary, no assertion;
2. the tested variable is a COPY of a result variable with several sources: `r = 0; .. r = e; break; .. q = r; if (q != 0)`, the
   shape an inlined search function leaves (r inside the function, q in its caller).
Probes (hash lookup of an inlined find, 6 forms): one copy (`r = e` and `r = 0`, `if (r)`) loses the test, two copies keep it,
no matter whether r starts as 0 or gets its 0 at the end, with `break` or `goto`.
**30.4 Counts.** 19 of 806 development functions have such a test; 18 of them were not read before. With the inverse in the
straight text (`Lift.facts`, `vain`, `anew`, `found`; choice `vain`: "" again where possible, else the result variable; res; 0 =
left as it is) the rows that differ in structure drop in 14, rise in 3 (the search takes the other choice), stay in 2.

**30.5 Ways that still go through a test they know (2026-12-23).** Inverse of 20.1: a way P -> S on which S's compare has a known
outcome by the rules of 20.1 and which still goes through S in the bytes proves that S did not begin with that compare while the
routine looked at it. Three sources, in the order the lifter tries them (`Lift.kept`, `settled`):
1. **two tests of one condition** (`Lift.twins`): S compares two variables which ONE test sets, both constant on one way: begin
   and end of an array, `b = n ? p : 0; e = n ? p + n : 0; while (b != e)`. While the end of the first test is handled only `b`
   is known; the way from the first to the second test is redirected after S had been looked at. The inverse gives each variable a
   test of its own, constants first, the size and the pointer as memory expressions written again.
2. **the value was computed again** (`Lift.anew`, now for any definition that reaches the test and can be evaluated there): S
   began with a load.
3. **a copy in front with a second reader** (`Lift.copied`): `q = v; if (q ..) .. q ..`.
Counts: 31 of 810 development functions have such a way, 22 of them were not read before. Straight texts: 5 more exact, 13 more
with fewer differing rows, none with more. With the search 7 of the 17 functions tried became exact.

**30.6 More sources of a surviving known test (2026-12-23).**
4. **the two tests differ in signedness.** `GoptConstantFoldCompareBlk` accepts == / != for any type word, but then asks
   `Tuple::CmpLeafs` 100a2480 whether the operands are equal. Two registers of class signed and unsigned are equal there (same
   size, classes 1..4 count as one group), two constants are compared as 64-bit numbers: -1 of a signed compare and 0xffffffff
   of an unsigned one are DIFFERENT, while 0 or 5 are the same in both. So a surviving known == / != test against a NEGATIVE
   constant says: one of the two tests is signed, the other unsigned (the shape of every array find: the loop returns an int
   index, the caller keeps it as unsigned and compares with (unsigned)-1). Inverse: the later test gets the other signedness
   (`Lift.vain`, `flip`; choice `vain` = "" flipped, "new" the older sources, "res", "0").
5. **a flag in a loop condition.** `do { if (C) { v = K1; .. } else { rest } } while (v == K0 && E);` keeps the exit test behind the
   loop. It differs from `break` only in which predecessor of a shared return gets the copy; with the operands of && exchanged
   an extra test is visible.
6. **a known constant that is CONVERTED at a return** (`xor al,al` from a 4-byte 0) marks a copy of one shared return statement
   (FgEarlyTailDup): the lifter must not replace it by a constant of its own (`Lift.consts`).

**30.7 First arm in front of the branch.** `if (c) v = A; else v = B;`: the FIRST arm is moved in front of the branch, after shared
loads and addresses have been settled. An address computed in front of a branch while the other arm computes the same address
inside its memory operand (`lea rcx,[r8+18h] / jne / mov rcx,[r8+18h]`) comes from `if (c) v = p + 24; else v = *(p + 24);`, never
from `v = p + 24; if (!c) v = *v;`, which reads through the register. The small-array accessor (local buffer or heap pointer) has
this shape. The routine that moves the arm is not named yet.

## 31. C++ exception functions: what the tables say about the source (2026-12-23)
Handler `__CxxFrameHandler3`; all 4,010 functions with such tables carry the /EHsc flag, 407 have a try block; 7,769 cleanup or
catch funclets. Tables: unwind map (state -> next state, cleanup funclet), IP-to-state map (exact address of each state change),
try map. Funclets get the parent's frame in rdx; a cleanup that addresses home cell i of the parent works on parameter i.
**31.1 States are objects.** State k = "object k needs its destructor". In a constructor state k begins behind the construction of
subobject k and all states end together at the end; in a destructor the function starts in the highest state and each state ends in
FRONT of the call of the subobject's destructor. Base and member give the same code. A `nop` separates a call from a state change
that directly follows it. The instruction scheduler does not run in these functions.
**31.2 A state change is a barrier.** The optimizer shares and forwards no load across it and drops no dead store there. States in
which nothing can throw are removed from the tables, but the barrier stays visible (hidden states).
**31.3 (old) Source forms** (rcobj writes them, rceh reads the tables): members / bases with destructors;
`new T(args)` whose cleanup calls operator delete on the unfinished object; a constructor whose own state ends early = a base with
an expanded constructor; deleting destructors; an object returned by value: flag cell set to 0 at the start (nobody has built the
result yet) and to 1 at the exact END of the construction of the result, so stores in front of that point are its expanded
constructor and a call right in front of it is an external one; a call whose returned pointer is used = result by value in a
temporary.
**31.4 Parameter bound.** A local variable or a cell only the cleanups use can sit in home cell i only when the function has fewer
than i+1 parameters or never reads register i: upper bound for the number of parameters (`Lift.most`).
**31.5 Adjustor thunks** (1,790 functions, 0.75 % of the game): `sub rcx,n; jmp f` = the function is virtual in two bases of
its class; text by `rceh.thunk`, 8 of 8 tried exact.
**31.6 (old) Counts.** 100 random functions with cleanups and no try block, straight texts without search: flat text 0 exact, with classes 36.
Forms still missing: local objects whose destructor is expanded in the main path, temporaries returned by value, class
parameters by value, functions with try blocks (together about 0.4 % of the game).

**The following blocks (31.3, 31.6 .. 31.12) are the work of agent exc, 2026-12-23, merged; every rule has a switch `RCOBJ_<name>=0`; they replace
the older 31.3 and 31.6 above.**

### 31.3 What decides whether a state stands in the tables

Order in the back end: `dop2_InitialOptsAndSetup` 100961b0 calls `EhStateNumbering` 1010a020 (states get numbers) and then
`EhSynchronousCleanup` 100996c0, behind the inliner and in front of every folding of constants.

* `EhSyncWalk` 10097d20 goes through the list with a stack of open states. A call whose callee may throw marks ALL states that are
  open at that place. These do not mark: a callee with the nothrow attribute (the front end gives it to `extern "C"` functions under /EHsc), a
  callee that was compiled before and cannot throw (bottom-up information, used only when reading it is deterministic), and every call
  inside the expansion of an inlined function of these two kinds. With the function's flag 0x20 (synchronous model, meaning taken from the
  context) off, every tuple that may trap marks the states (`EhMarkLiveStates`).
* `EhSyncCheckDead` 10098880 looks at the mark when the state ends; `EhSyncCleanDtor` 10098b90 takes unmarked states out. The place of
  the state change stays a barrier (31.2).

**So: a state is in the tables exactly when, at the start of the optimizer, it held a call that may throw.** Two uses:
a state in the tables that holds NO call in the final code held one that was folded away later (rule `ghost`), and an object without a
state may still have a destructor: nothing in its scope could throw. A callee declared `extern "C"` never marks: called functions
have to be declared with C++ linkage in the text (`rcbatch`).

`ItfProcessFunclet` 10191810: the set of places the piece of a state can read is built once and added to the sources of every call in the
state, the sets of the outer states included. That is why stores into such places survive in front of a call and only there.

### 31.6 Pieces: the comparison

A piece has no text of its own: `rceh.owner(addr)` gives the function, `rcread.start / lifted / one` lift that one, `rcbatch.run` compiles its
text and takes the code of the piece out of the object file: unwind info of `rt_fn` -> handler data -> unwind map entry `s` (cleanup) or
try map / handler `h` (catch), followed through the relocations, never through symbol numbers. `rceh.pieces()` = the piece's place in its
function's own tables. Names for the comparison: a compiler-made destructor or delete of a class of `rcobj` stands for the address in the class name
(`.._D<addr>`, `.._X<addr>`, `rccmp._ROLE`).

### 31.7 Cells of the compiler in the frame (`rcfn._states`, `_aliases`, `_cookie`; `rceh.cells`, `pins`, `homes`, `taken`)

State word (-2, stored once), result flag, one cell per address a piece reads, cookie. They are found through every register that holds
a copy of rsp (r11 or rax of the prologue, rbp): the copy is followed through the flow graph until a call or a new value destroys it. Their stores are
taken out of the list, the cells are walls for the objects of the frame. Marks left in the text: `FUN_e001+s()` state change, `FUN_e801()` result
complete, `FUN_eaNN(p)` address stored into the NN-th cell a piece reads.
The area is given out by ascending size (section 9). An object of which only the address is used, right in front of such a cell or in a home cell, is
therefore 1 byte: an empty class (allocator tag).
The home of a parameter that lives in a register is given to the first variable that needs a cell.

### 31.8 Rules (functions with tables, sample of 400, seed 7; `rules.py`, `lifts.py`)

394 of the 400 functions can be lifted, 256 exact. "changed" = the text differs when the rule is off; the rows of `RCOBJ_<rule>=0` against all rules on.

| rule | changed | exact with / without | fewer / more rows | what it undoes |
|---|---|---|---|---|
| `result` | 58 | 58 / 0 | 58 / 0 | object returned by value, built or named next to temporaries |
| `dtor` | 41 | 22 / 0 | 41 / 0 | destructor expanded in the main path, called out of line in the piece |
| `built` | 28 | 18 / 2 | 26 / 0 | object reached through a pointer: constructor or destructor expanded |
| `try` | 25 | 12 / 0 | 25 / 0 | `try {..} catch (...) {.. throw;}` |
| `vnew` | 18 | 18 / 9 | 9 / 0 | `new` as a statement of a function without a value |
| `ghost` | 17 | 17 / 4 | 13 / 0 | state that holds no call in the final code |
| `pinobj` | 14 | 11 / 0 | 14 / 0 | constructor of a frame object expanded, its address in a cell |
| `part` | 11 | 5 / 0 | 10 / 1 | base or member complete first, then the whole object |
| `glob` | 10 | 10 / 0 | 10 / 0 | constructor / destructor of a global object |
| `home` | 10 | 8 / 0 | 10 / 0 | the parameter itself lives in its home |
| `nested` | 9 | 9 / 0 | 9 / 0 | `v = new (p) C(..); f(&T(v))` |
| `param` | 9 | 8 / 2 | 7 / 0 | class parameters taken by value |
| `split` | 8 | 3 / 0 | 5 / 0 | halves of one variable |
| `novalue` | 7 | 6 / 0 | 7 / 0 | second attempt: the function returns nothing |
| `vol` | 7 | 7 / 0 | 7 / 0 | an object with a state is not `volatile` |
| `classes` | 4 | 3 / 0 | 4 / 0 | iterator class by value in a function with a try block |
| `alive` 3, `ctor` 2, `again` 1, `hidden` 1, `place` 1 | 8 | 5 / 0 | 8 / 0 | see below |
| lifter, 200 functions: `pin` | 22 | 130 / 115 | 22 / 0 | address stored into a cell a piece reads |
| `gs` | 14 | 130 / 127 | 13 / 1 | instructions of the cookie check |
| `fork` | 7 | 130 / 125 | 7 / 0 | two calls whose equal tails were joined |
| `undef` | 5 | 130 / 127 | 5 / 0 | arguments a prototype has too many |
| `pair` | 5 | 130 / 129 | 5 / 0 | `if (p->f) p->f(p->x)` |

`dtor`. The piece calls the out-of-line destructor; its lifted body (`rcdtor.body`) is looked for behind the state and at every way out of the scope
and becomes the inline destructor of the class. Differences between the two copies: values known in the main path (tests folded, stores to a dying object
gone); one more level inlined in the out-of-line copy (`Body.back`); an imported empty function called only there (`Body.drop`, 0x142c176f8 = the container
base of the library).
`result` (flag cell). What stands in front of the store of the flag builds the result, what stands behind uses it by name or destroys temporaries. The call's rax
used as the address of the object = a temporary, `lea` of the cell again = a named object. The flag store itself is dead when nothing behind it can throw.
`vnew`. `new` as a statement of a function without a value: the pointer left in rax is a by-product. A null value set in front of the test belongs to the else arm.
`ghost`. A class with an `s8` member that is 0 and a destructor `if (f) ((void(*)())f)();`: folded behind `EhSynchronousCleanup`, the state stays (0x1425fdd10, 42 B).
`glob`. Piece `lea rcx,[g]; (add rcx,k;) jmp ~Base`: `((T*)&g)->~T();` in an exit function, `((T*)&g)->T::T(args);` + `atexit` in a start-up function. The explicit constructor
call, not placement new: placement new keeps the address in a cell.
`part`. Two states of one place side by side: first a base or member at offset 0 is complete, then the whole object.
`ctor`. Calls between the first store into an object and the start of its state belong to its expanded constructor.
`built` / `pinobj`. The address the piece loads is that of the object: destroyed behind the state = `((T*)p)->~T();`, otherwise it is under construction =
`((K*)p)->K::K(args);`. With the address of a frame object the pointer has to be a VARIABLE (`p = (P)&v; ((K*)p)->K::K(..)`): with the address
written in place the cell for the piece is missing.
`param`. **A class parameter taken by value is destroyed by the function itself**: outermost state, entered before anything is called, its cell is the home of the
parameter (filled in front of the prologue) or its place on the stack, and the destructor (called or expanded) stands behind the state, in front of the return
only. Several such parameters: the last one has the outermost state. The value left by the destructor's last call is no return value. For parameter 0
the same bytes are a member function; that reading comes first. All 126 functions of the game with K > 0: 62 exact (0 without), 3 fewer rows, 0 lost;
41 of the others fail at overlapping objects (31.10). Name clash: `rclow` has an option `byval` for small structs (35.2); this switch is `RCOBJ_param`.
`classes`. In a function with a try block a parameter whose home is filled in front of the prologue, that no piece reads and that the function steps is a class of one
pointer taken by value (iterator): such an object is not kept in a register for the whole function where an exception may pass.
`home` / `split` / `alive`. The parameter itself is stepped, not a copy; moves between two halves of a variable made by the allocator are taken out.
`unused`. An unused declared parameter keeps its home cell; a cell of the compiler above empty homes tells how many there are. Try functions: 82 exact with it, 76 without; no text of the 400 changes.
`fork` (`rcjoin`). A diamond whose two arms only load the same argument registers (constant, register, address of a frame object) did not exist in front of register allocation, because
`SsaSearchCmovs` would have made a conditional move of it: two calls, whose equal tails `FgTryTailMerge` joined.
`undef` (`rclow.defined`). The last arguments of a known prototype that lie in registers another call has destroyed on one way to the call: the prototype has too many.

### 31.9 try blocks

Region of a state without a piece whose number is the low state of a try. 204 handlers in 22 forms, all but about 6 are `catch (...)`, about 196 end
with the rethrow (`FUN_142937684(0, 0)` = `throw;`). The handler is lifted as a function whose second parameter is the frame of the parent: `frame + N` is the variable of the
parent whose value is stored into that cell. A cell that keeps an OLDER value of a variable is a variable of its own (the start of the range that is
destroyed again). `if (c) { x = V; do {..} while (c); }` in a handler is `while (c)`.
Not written: handlers of a type (5 functions), handlers that return (1).
All 203 functions with try blocks: 82 exact, 102 of the 184 catch pieces of the functions that can be lifted.

### 31.10 Open forms, counted over the whole game (functions; 3,806 with tables)

* **An object outlives a temporary it was built with**: states i (temporary, to t), j (object, to i), k (the same object, to t): 205. A base or member whose constructor takes a
  temporary 57 + 28 (0x142656110: `D(..) : m0(this, 1, text(T(a, b)), ..)`), a local initialised with one 56 + 14 (0x14257e380), pieces with a body of their own 27 + 11. It is
  behind "object used outside of its scope", the most frequent reason left (19 of 400).
* Member of a frame object under construction (`add rcx,N` in the piece) about 90; static locals (`guard &= ~1` in the piece) 4; imported destructors 4 (need a dllimport class: 102.44).
* An object the frame partition has cut into several variables (the destructor reads behind the first one; closure objects, 0x1425c7470): refused.
* 0 shared between a test and the null value of a new expression (0x1425e2cd0).
* Reader outside of the exception forms: `mov eax,[p]; and al,3; cmp al,1` is a 4-byte load, the text gives a byte load (0x14148a470, 0x141486cc0); loop
  pointers based at a field (0x142681450 and three more, 7 rows each); `mulhi` cannot be lifted (20 of the 203 functions with try).

### 31.11 Measured

Start state of the copy against the final state, same functions, one run each (seed 7 / 31):

| sample | start | end | lost |
|---|---|---|---|
| 400 functions with tables, 24-900 B | 118 (29.5 %) | 256 (64.0 %) | 0; 12 of the inexact ones have more rows (up to 15) |
| 300 pieces | 0 | 215 (71.7 %) | - ; 55 have no code to compare because the parent could not be raised |
| 2,000 random functions | 1,187 (59.4 %) | 1,212 (60.6 %) | 0 |
| - of these plain 1,953 | 1,181 | 1,184 | 0; 3 inexact ones with a cookie have more rows |
| - with tables 33 | 6 | 16 | 0 |
| - pieces 14 | 0 | 12 | - |
| 126 functions with a class parameter by value (K > 0) | 0 | 62 | 0 |

Reasons left in the 400: raised but not exact 79 (25 of them within 8 rows), object used outside of its scope 19, form body 8, cannot be lifted 6, object without a
name 5, value set in an expanded body 5, constructor of an object 3, 14 reasons with one or two functions each (19 functions).

Not explained: 0x1426a6770 (147 B) is exact when it is lifted and compiled alone, and has 11 rows inside the run over all 203 functions with try (its text after lifting the 151 functions in front of
it is the same as alone): something outlives a function in that process. It is counted as not exact above.

### 31.12 Meeting the newer rules of the main tree (trial merge of 14:52, `run/x/merge.py` -> `snap/m1`)

Four text conflicts: in `rcfn`, `rclow` and `rcread` both sides add at the same place (keep both), in `rcbatch` one expression (`(?:T_@)` -> `(?:[TQ]_@)` in the newer form of the main tree).
`rcfork` stays the old tool, the new module is `rcjoin`. Two rules meet:
* option `pred` (`straight`: a test at the top without a copy went through a variable) must leave loops alone that hold a state change: of the 64 loops in functions with tables that are closed by a jump and
  tested at the top 52 hold one, and the plain `while` is exact for them (0x1425efab0, 0x1426d1510, 0x1414853d0, 0x141485460, 0x1426a6770). `LgDontDupLoopTest` 100483b0
  refuses test blocks with a tuple of kind 0x15 and operation 0x555; that this is the state change is not checked.
* `outgoing` takes a lone `mov dword ptr [rsp+0x20], 0` for a fifth argument; in a function that returns an object it is the result flag nobody reads (0x1426c02e0).

| | main tree alone | with this block |
|---|---|---|
| 400 functions with tables | 129 | 257 (nothing lost against the copy) |
| 300 pieces | not measured (0 of the 14 in the random sample) | 223 |
| 2,000 random functions | 1,230 (61.5 %) | 1,255 (62.8 %), 0 lost (state before the `pred` limit was widened from the first block to the whole loop) |
| 203 functions with try: exact / catch pieces exact | not measured | 82 / 145 of 193 |

## 32. Switches, memory reached by pointers, own objects behind a pointer, what is known about a callee (2026-12-23)

**32.1 Switch lowering** (read in full). It happens while the front end's stream is read, so the first list already holds the
lowered form. `SwGenSwitch` 101655d0: `SwNoDefault` 10165830 (default = `__assume(0)`), `SwTidyCases` 10165660 (neighbouring
values with one target become a range; a case is dropped when its target is the default, or its block starts with a plain jump to the
default's label or to where the default jumps), `SwChooseMethod` 10165880.
- `SwNumCases` 10165ad0 counts compares (single value 1, range 2). `SwSelectType` 10165a40, table 0x10016360: speed (6, 4, 3, 255),
  size (10, 4, 3, 0). Fewer than 6 compares (size: 10): linear search. Otherwise operand <= 8 bytes and (max - min < 255 or
  <= 4 * compares): jump table. Else binary split (`SwBinarySearch` 10167360: `cmp x,C; jg upper; je target`, both halves again
  through the choice). For size the table is taken only when it is smaller than the linear search.
- Linear search: `SwMdDoCmpAsSub` 10165bb0 (optimizer on, operand <= 8 bytes, single ascending values >= 0; score 1 per difference of 1,
  + 3 per value outside imm8 whose difference fits imm8). Score > 0: one switch tuple 0x550, lowered by `SwMdLowerSubSwitch` 10155690
  to the subtract chain (`dec` / `sub t,diff`, `je case`, the last `sub` becomes `cmp`). Score 0: plain compares (range `cmp x,lo; jl
  default; cmp x,hi; jle target`).
- Consequences for reading: a subtract chain shows EVERY case of the source, also those that lead to the default or to the place of the
  value before (they had statements or labels of their own); a dead `dec / sub / cmp` behind the last jump is one more case whose
  body equals the default. Arc order: default side first, then the cases from last to first (`FgCaseArcs` 101a6050 + §22.3).
- Counts: subtract chains 0.64 % of the functions, jump tables 0.36 %, any switch 1.01 % (over 900 B 16 %).
**32.2 Range tests.** `GoptRangeCmpFold` 10155b40 joins `x >= a && x <= b` to `(unsigned)(x - a) <= b - a`. `add r,-C; cmp; ja` 0.18 %,
`lea r,[s-C]` 0.36 %, `sub r,C` 0.08 % of the functions; by §18 `add r,-C` means a named variable with two uses.
**32.3 Variadic callees.** A double for `...` travels in the xmm register AND the integer register of its place. A function is variadic
when its prologue stores r_j..r9 to the home cells and it takes the address of home cell j (122 functions; 3,947 call sites in 1 % of the
functions; table `data/variadic.json`). The number of fixed parameters is not visible at a call site.
**32.4 What a pointer may reach** (`ComputeReachesAndAliases` 101ca080; every line probed, `al1.cpp`, `al2.cpp`). Independent of the order
of the statements:
- a parameter reaches everything except the function's own objects;
- the address of an object or global, with any index, reaches only that object;
- a pointer loaded from memory or returned by a call reaches also every own object whose address leaves the function anywhere
  (passed to a call, stored to memory, handed over inside a struct), even when that happens later;
- an 8-byte number loaded from memory and added to a parameter makes the address unknown as well;
- a variable reaches the union of what its definitions reach;
- a call changes only own objects whose address leaves the function.
The reader's model is `rcmem` (`Ctx.reach`).
**32.5 An own object written through a pointer variable** (`this` of an inlined member function). The address takes the pointer's place
behind the first round of single-use joining, so what was stored through it and read again stays apart: two bit fields set one after
the other keep `and x,mask` + `bts x,31`, while the same two statements on the object itself fold to one constant. Text form:
`p = &obj; *p = *p & C1; *p = *p | C2;` (rclow.bits, rcread `via`). 0.37 % of the functions hold the pair.
**32.6 Partial availability.** A named place (own object, global) whose value stands in a register on one way to a join and was changed on
the other is read again only at the end of the changed way; the source reads it once behind the join. Not done for places
reached by a pointer (those are read again at the join). Inverse: `Lift.partial` (probe `pre1.cpp`).
**32.7 What the compiler knows about a callee whose body stands in the same file.** Without /GL too: the file's functions are compiled
callees first (`CgBuildCallGraph` 10115bb0, `CgBottomUpOrder` 10136260; the callee may stand below the caller), and each leaves a
record (`BottomUpInformation`, made by `ItfFuncInterf2` 1004fff0 / `ItfSummarizeFuncInterf` 1004f680, read by `ItfBuildCallInterf`
100d0d40): no unknown kills / references, globals changed / read, memory changed / read behind which parameters, parameters
that do not leave the callee, parameters returned, no throw, no return, only repeatable intrinsics. Templates, inline functions and
member functions count as well. Not for a call to the function itself. Probed effects (`know1..3.cpp`):
- a value read from memory survives the call when the callee changes nothing it could be; an own object handed to such a callee has not
  left the function;
- two equal calls of a callee without effects become one, an unused one disappears, and such a call may move behind a later call
  (`Tuple::CallSideEffectCardinality` 10181420 = 0);
- a `static` callee's killed registers are known: values stay in volatile registers across the call (4,000 random functions: at most 5
  cases, so nearly everything in the game has external linkage);
- unread parameters are still passed.
`__declspec(noalias)` on a declaration gives the memory part for a callee in another file (`ItfBuildNoAliasCallInterf`).
**32.8 Objects in different arms.** `StackPack` (§9) joins an object to an existing cell when their lifetimes are apart and size <= 2 *
cell size: two objects of similar size at different cells had overlapping scopes (rcread `scope`).

## 33. What a register that was passed over says about the source (agent reg, 2026-12-23; merged)
`NColDeterminePhysregAvail` (10069570) takes, for a value without a partner, the first free register of rax rcx rdx (used
callee-saved ones) r8 r9 r10 r11. NColor runs before Schedule. So a value in a LATER register proves that the earlier one was busy, or
set aside, over the value's whole life in the order in front of the scheduler. What may excuse a passed register:
- the value has a partner (copied to or from a register, argument of a call, shift count, base of a `lea`);
- the passed register lies in the preference window of another value (15 tuple NUMBERS around the copy; placeholder tuples count);
- it had been free for less than one tuple (3 for float).
`rclow`: `chosen` (load or address filled by free choice), `window`, `passed` (argument on some way), `gone`, `chain`, `livein`.

**33.1 The value in rax is returned** (`skipsrax`, option `keep`). Behind the last instruction that touches rax, on a way to a
return, a load or an address was put into rcx, rdx, .. ; or the value was copied out of eax (`mov ecx, eax`, not directly behind the call)
although nothing reads eax any more: rax was still live, so the function returns what lies in it (the result of the last call,
mostly) and is not void. Pairs void / returned compiled: 0x1407f7df0 5 -> 0 rows, 0x140b299b0 5 -> 0 (the copy), 0x141714fc0 4 -> 0.
Traps: a load of an argument for a call on another way is no free choice (`passed`); a copy into eax within 16 instructions behind
may have set rax aside. 8,000 random functions: 104 changed, 76 exact with, 2 without, none lost.

**33.2 The returned variable had its constant early** (`early`). The same sign in front of the `xor al,al` / `mov al,1` of a return: the
result variable was set further up. Text: `r = c;` at the top, other values assigned on the way, one return (rcalt.result). Trap: with a
call behind the assignment the variable would have needed a callee-saved register, so only the stretch behind the last call counts.
0x1407bbac0 6 -> 0 rows, 0x141b49050 6 -> 0, 0x141b1fc00 28 -> 0. A copy out of rax up to 18 instructions in front on any way excuses the
register as well (`behind`). 8,000 random functions: 22 changed, 13 exact with, 6 without, none lost.

**33.3 An argument that is only handed on** (`stay`; passes, sits). In front of an indirect call or a call without a known
prototype: the call target or another value lies behind an argument register that nothing reads any more (`mov r8,[rcx]; call [r8+8]`
with rdx = a1 untouched): that register is an argument of the call. Same for a value that sits in rdx from the start although rax was free
(`and edx, ~3; lock ..; call`). 0x141a2c340 2 -> 0 rows, 0x14212b000 and 0x1422e4ea0 3 -> 0. Extends 29.2 (untouched parameters).

**33.4 A store of 0 in front of the store of a table address** (`zero`). `xor edx,edx` for the zeros while `lea rax,[table]; mov [p],rax`
is the only other use of rax: both lived together; a 0 first used behind the store of the address would have found rax free. So a store of
0 stands first in the source. 0x1425a6070 8 -> 0 rows.

**33.5 Value or address loaded first** (`rank`; NColPrioritizeCandidates 10184d70). In `mov [p+c], v` with p and v loaded for this store
alone both lives end together; the shorter one is served first, so the one loaded LAST has the earlier register. The compiler loads the
address first, then a value that is a plain place in memory. v in the later register: v was loaded first, it stood in a variable.
0x1425fe820 3 -> 0 rows (naming the address instead: still 3).

**33.6 Struct copy against member copies: not decided by the bytes** (axis `whole`, rcwhole.every). A struct copy (LoMBAssign 10045f80)
leaves 2 placeholder tuples (op 0x577) behind, so the preference window of a call result in front of it ends one member earlier and a later
piece gets rax in place of rcx (0x1400d7fe0: 45 against 47 tuples, 2 -> 0 rows). Taking the struct copy always: 7 functions won, 6
lost (4,000 functions). "The pieces change from rcx to rax" does not separate the two (1 won, 2 lost with the change). Both are tried.

**33.7 rcreg**: `rcreg ADDR [k=v ..] [all]` compiles the first text with the recorder, aligns it with the game's code and
names the first decision of the allocator that differs. Later differences are consequences. Letting the search try the changes at
the root's two lifetimes first (`rcread.focus`, RC_FOCUS=1) brought nothing: 64 functions, 44 exact against 45, 219 s against 189 s.
Found on 2026-12-24: that measurement says nothing about the idea. `rcreg.lines` needs the source line of an instruction, the compiler runs of the
search (`rcbatch.compile`) do not carry one, so `focus` always gives None and the switch only costs time.
Off.

**33.8 Callee-saved registers in another order: an object** (`rcread.directed`, RC_REG=0 switches it off). The root loses its register to
a lifetime y that the game served first and ours later. When y is a variable, making it a one-member object (a smart pointer) gives it
the higher rank: 67 functions of this class, y is a variable in 50, exact with this one change in 34, fewer rows in 42; making the root
itself an object: exact in 0. Tried once behind the axes (up to 3 decisions one after the other). When y is a parameter (12 of 67) the
reason is open.

**33.9 What it brings.** 64 functions of the class (seed 11; some of them were used to find the rules): exact before any search 12 -> 22, none
worse. The whole reader with 4 s per function solves 45 of 64 with and without, 182 s against 178 s: its search found the same changes
already. The gain is in the first text (8,000 random functions: 33.1 +74 exact, 33.2 +7, 33.3 +3, 33.4 +2, 33.5 0). 33.6 is kept only
when it settles the function; as a start for the search it hid the way for 0x14026f9b0.

Corrections: §6 "15 tuples" are tuple numbers, placeholders count. 29.8 "a store's value before its address" does not hold for a value that
is a plain place in memory (address first, 33.5). The class "registers" of missclass holds mostly other things, see the census.

## 34. Loops, early exits, registers saved in vain: read and inverted 2026-12-23 (lead)

**34.0 Loops the optimizer leaves as they are written.** `LgFindLoops` 10072360 asks `LgFindTryInLoop` 10197380 for every loop when the
function's flags +0xe4 have a bit of 0x4800000 (exception states). It walks the loop's blocks: a tuple of op 0x54b, 0x54d, 0x54f, 0x551 or
0x578, or a definition of a register with flag 0x2000 (or a symbol with bit 0 of byte +10), i.e. a change of the exception state, sets bit 2
of the loop's flags +0x4c; `LgFindLoops` then sets bit 0 on this loop and on every loop around it (bit 0 is also the mark of a loop with more
than one entry). Such a loop keeps its test at the top (`LgZtripTest1` 100496c0 returns at once), gets no landing or sink pad
(10106440, 10106ae0), no unrolling (`LurClassifyLoop` 10088700), and `GoptOptimizeLoopHelper` 1015c4c0 does no code motion, no induction variables,
no strength reduction, no scalar replacement. Recorded on 0x1414853d0 (`ztrip.py`): the loop with the state change has flags 5, the catch
block's loop without one has 0 and is turned round. *Inverse* (`rclow.Lift.barred`): a loop that holds a state change is printed exactly as the
bytes have it: test at the top, no index recovered, no field promoted.

**34.1 When a loop's test is copied in front of the loop** (`LgZtripTest1` 100496c0). The loop must be closed by ONE unconditional jump
from its tail block to its head. `LgHasZtripTest` 1004a810: the head block ends in a conditional branch whose TAKEN target lies outside
the loop, directly in the parent loop (anywhere when there is no parent). `LgUsefulZtripTest` 10102a90: not when the body is empty (then
`FgJumpInvert`), nor when the tail holds only the jump and all blocks between are bare conditional branches. `LgDontDupLoopTest`
100483b0: not when the head holds the call tuple with id 0xde or a tuple 0x555 of kind 0x15, nor when the body does not follow the test and
the exit block is itself a loop's first block (`LgIsLoopBody` 101a97c0). The SIZE of the test plays no part.

**34.2 A loop still closed by a plain `jmp` with its test at the top** (1.1 % of the functions) therefore had a first block that did not leave
the loop: the whole condition went through a variable, `while (it.valid())` with an expanded function `if (..) return true; return
false;`. The first branch leads to `b = 0` INSIDE the loop, so nothing is copied; jump threading removes the variable later.
`Rows.straight` marks such loops, `predicate` writes `while (1) { if (A && B) { b = 1; } else { b = 0; } if (!b) break;`. It must be the
`if / else` form for a single test: `bool b = A;`, `A ? 1 : 0` and the plain condition are all rotated (probe on 0x14075f600: 0 rows against
8 to 13). 13 spellings of a loop with two tests (0x140b44da0): only the variable stays unrotated. Of 86 functions 5 were exact before, 24
after (option `pred`). A join further up reached by a jump back is no loop (cold block at the end): not marked.

**34.3 A test whose outcome is known and that is still there** (option `thr`, `Lift.still`). The hash-table loops test the table pointer a
second time behind the first `if`. Nested inside the first `if` the test is removed (it is dominated by the way on which the outcome is known);
standing BEHIND it the block is a join when the assertions are applied, and jump threading takes the other way past it afterwards. So a
surviving test that an earlier one settles on every way left to it stood behind the block of the first: the ways round it lead to it
again. 14 functions of the hash-table family 5..25 -> 0 rows.

**34.4 Strength reduction** (`LoptStrengthReduce` 1015e900, up to 32 rounds). `LoptFindCandidates` collects operation(induction variable,
region constant), conversions included; each becomes a new variable (`LoptMakeIVorRC` 1015e210); `LoptInsertIVUpdates` 1015e410 puts its start
into the landing pad through `LoptGenExpression` 100cd090 as ONE ASSIGNMENT PER STEP of the chain, and its step behind each step of the parent.
So `lea r,[i*k]` without a base, or a separate `mov r32,r32`, in front of a loop is an address computed in the loop from the counter. Option `idx`:
an address stepped next to a counter that goes up by one, once, at the top level of the loop, whose start holds the counter and
stands between the loop's test and the loop, is written at the loop's top. 8,000 functions: changed 277, exact with 43 / without 9, fewer 37,
more 3, none lost. For counters that go DOWN or start at a constant the index form is wrong more often than right: left alone.

**34.5 Scalar replacement** (`LoptScalarReplace` 1015a0d0; corrects gopt.md 6.7). A place with a region-constant address that the loop only
reads and writes by plain loads and stores of one shape, at least one of them on every way through the loop, is kept in a new variable R: load
in the landing pad, `R = value` at each store. `ItfWithOperandInRange` then decides about the store: something else in the loop may WRITE the
place: no replacement; something else may READ it (a load through another pointer is enough): `place = R` STAYS in the loop behind each
`R = value`; nothing does: one store behind the loop. Inverse (option `rep`, `Lift.promoted`): a loop register that is loaded from
the place in front of the loop, set by a COPY of a value that is used on its own as well, and stored to the place right there is the place itself,
read again wherever the register or the value is read behind the store. The copy is the mark; a variable of the source is one register
(probe idx1.cpp: `t->last = (t->last - 1) & m; .. d[t->last]` against `i = ..; t->last = i; .. d[i]`). The scheduler may
have put the store behind other uses: it goes back next to the copy first. 24 of 8,000 functions: 13 -> 2 rows (0 with `ret=value`) or exact.

**34.6 The entry test in front of the prologue** (`MdmEarlyExits` 10252c60, called at the very end from `dop2_CodegenFinish` 10091c90, behind
`LateGlobalOptimize`). Conditions: frame register rsp; more than one instruction in the prologue; a conditional branch within 8 tuples
behind the prologue marker; no call, marker or label on the way; it leads straight to the epilogue; the tuple in front of the
branch is its compare, whose operands are constants or registers that nothing in front of it writes or reads. The prologue and all
that stands between it and the branch then go BEHIND the branch, which gets its own `repz ret`. Backwards: up to 8 tuples behind such a test may
have stood in front of it in the source; a callee-saved register saved there although all its uses are behind the test was defined in front.

**34.7 A register saved and never used** (`NColCanRecalc` 1009ae10 writes `pointer + C` out again at each use): §33 / copy kep N.1 has the
rule in the lifter; `rcsub` tries the member object's range in the search (which accesses go through the pointer is not
in the bytes: no order rule is better than half). 220 missed functions: 61 exact with this one change.

**34.8 What is left in rax.** Statistic over 3,529 functions with a debug record (`retstat.py`): a value made for the returns alone on every way:
returns a value 1,090 / void 311; the result of a call left there on every way 90 / 253; a value also read by others 40 / 390; the old value of
an atomic exchange 1 / 36. A scratch register other than rax used while rax holds something is NO proof of a value on its own (value 10,
void 70): the preferences of the allocator have to be excused first, see §33.1.

## 35. Calls in front of the return, and what the outgoing argument area shows

**35.1 When a last call becomes a jump** (`LoFinalTryCallRetToJmp` 1016cba0, run at every epilogue marker by `LoFinalRunAtEnd`
100e0760; decision `LoCheckCallRetToJmp` 1016cfe0). In front of the epilogue only restores of saved registers and marker tuples may
stand, then the call. Conditions: the arguments need at most 0x20 bytes, or the caller's own parameter area is large enough and every
stack argument is unused by the callee (`MscParamIsDead`) or moved into its place between the last call or branch and this call, whatever its value
is (corrected 2026-12-24: `ArgumentIsSameSlotParameter` 1016dad0 only decides whether that move is dropped; see 69.7); behind
the call nothing but writes of saved registers and rsp; and **no points-to operand of the call (destination or source list) holds a
symbol of kind 3, 4, 5 or 6: a temporary, local or parameter of this function**, i.e. the callee cannot reach an object that dies with
the frame.

**35.2 A small struct passed by value keeps every call a call.** A parameter of class type (1, 2, 4 or 8 bytes, an empty tag class too)
is address-taken from the start, so it is in the points-to set of every unknown callee: probes `tail1.cpp` a1 .. a8, b1, c2, c3: the last
call stays `call F; add rsp, N; ret`, even when the parameter is never read. Scalars whose address goes through inline functions, a local
struct handed on by value and a tag temporary do not have this effect (b2 .. b5, a3, c1, a7). Recorded signatures (all functions with a
debug record, no frame address): small struct 72 calls against 9 jumps.
Second mark of such a parameter: stored to its home cell in front of the prologue and read back behind a store through a pointer.
*Inverse* (`rclow.stays` / `byvalue`, option `byval`): a call directly in front of the epilogue with none of the reasons of 35.1 in sight
makes one parameter a struct passed by value: the homed one that is read back, else one nobody reads, else one more behind the last
(it changes no other code). Not from the bytes: WHICH parameter it is.
*When the call proves nothing* (read in 1016cba0 / 1016cfe0, probes `shex.cpp` e1 .. e9, s1 .. s6):
- **A way joins behind the epilogue marker** (label at a `pop` or at `ret`, as in shrink-wrapped functions): the search for the return
  meets a label tuple and gives up, the call stays (e7).
- **A way joins between the call and the marker** (label at a restoring `mov` or at `add rsp`): the exit is shared. The routine adds up
  the bytes from behind the call to the end of `ret`, minus 4 when the frame is the argument area alone. Shorter than 8: the exit is
  COPIED behind the call and the call becomes a jump (e1: 1 byte, e2: 6); 8 or more: the call stays (e3: 11). The copy is made only
  when the function is built for speed (state +0xdd08, bit 23 of the option word, `MscProcessPragstat` 10189b30); under /Os a shared
  exit always keeps the call (s1, s2, s6). 4,984 functions of the game are built for size (kit list).
- **Cleanup and catch pieces** (`EhMakeFunclet` 100457c0 sets +0xe4 bit 0x80000): no jump when an instruction of the piece's last block writes register 3 (rdx,
  in which the parent's frame arrives; numbers as in `rcil.regname`): a cleanup call with one argument is `lea rcx,[rdx+N]; jmp F`, one with
  two arguments (placement delete) keeps `push rbp; sub rsp,20h; mov rbp,rdx; ..; call F` (probe `fun3.cpp`).
Before these three conditions the mark fired in 242 of 8,000 functions, 105 of them exact without it.

**35.3 A conditional jump to another function.** When every call became a jump, `TryRemoveArgumentAreaFromStackFrame` 1016d6d0 takes the
argument area away (`StackHasOnlyArgumentArea` 1016d920, no call left, rsp used by nothing else) and runs `FgFixInvertedBranches` 100b4140
at each removed `add rsp`: a branch over nothing but a jump is turned round and takes the jump's target. So `jcc F` = `if (C) return F(..);`
with all arguments in place already, THE CALL ARM DIRECTLY BEHIND THE BRANCH. Probes e1, e3, e4, e8 (`if (i) return h(i); return 0;`,
`i ? h(i) : 0`, result variable, `if (i) n(); else ..`) give `jne h`; e2, e5, e7, e9 (the other arm first) give `jne L .. L: jmp h`.
*Inverse* (`rcfn._conditional`): the six bytes of the branch are read as an inverted branch over a jump. 0.28 % of all functions.

**35.4 Fifth and later arguments a callee does not show** (forwarding thunks, callees that never read them, calls through pointers). The
argument area is the lowest part of the frame, and stores nobody reads do not survive the optimizer: a store below every place that is
read or pointed to, made on every way to a call behind the last call before it, is an argument of that call, and the register arguments
in front of it exist too. *Inverse* (`rclow.outgoing`, option `out`): 64 of 8,000 functions change, 27 exact with it, 13 without, none lost.

## 36. String and block intrinsics (`CgiLowerIntrin` 10151f20, behind the optimizer)

The intrinsic stays ONE tuple through the whole optimizer and is written out only here, so nothing of its loop was moved, merged or
strength-reduced. Codes: 0xa5 / 0x34d strcmp / wcscmp, 0xa6 / 0x34e strcat / wcscat, 0xa7 / 0x34f strlen / wcslen, 0xaa memcmp,
0xac memcpy, 0xad memset; 0x96 / 0x97 block move / block init (struct copies, array initializers).

**36.1 strlen, wcslen** (`CgiStringLength` 101508d0, `CgiStringLengthMain` 10150660). The pointer goes into a temporary of its own, the
counter starts at -1, then: label, `inc`, compare of [POINTER + counter * size] with 0, `jne`. The pointer is the FIRST part of the
address; a loop somebody wrote (`do ++n; while (p[n])`) is strength-reduced and never has this form (probe `str3.cpp` c1). 716 of the 804
loops of the game with this shape have the pointer first.
**Without a destination nothing is written at all** (first test of 101508d0). So the reads of the loop itself are no readers: a counter
nobody else reads is an argument of the next call, or the function's result. *Inverse:* `rclow.strings` (text) and `Lift.turns`
(readers), option `str`. `mov eax, eax` in front of the return: the length was converted to 4 bytes and widened again, the function
returns 8 bytes. Sample of 160 functions with such a loop: 0 exact before, 44 now.

**36.2 strcat, wcscat** (`CgiStringCat` 1014e1d0, `CgiStringEndMain` 1014e600). The end: temporary pointer minus one element; label, plus
one element, compare [pointer] with 0, `jne`. Then: a constant source becomes a memcpy of its length including the 0 (36.4); any other
source a loop with ONE index for both addresses, starting at 0: load, store, `inc`, test, `jne`. Not wired yet.

**36.3 strcpy** has no routine here: it comes from the front end as a loop and goes through the loop phase, which keeps the distance
of the two pointers in one register: `sub d, s; L: mov c, [s]; lea s, [s + 1]; mov [d + s - 1], c; test c, c; jne L`. *Inverse:*
`rclow.strings`. The loop is verified in probes only (`str1.cpp`); not traced through the loop phase.

**36.4 Blocks.** `CgiBestBlockIntrinExpansionMethod` 101533f0 decides alone for memcpy, memset, block move and block init: 0 plain moves
(`CgiUnrollBlockIntrin` 10151a10), 1 SSE moves (`CgiUnrollXMMBlockIntrin` 10153030), 2 `rep` with bytes, 3 `rep` with the alignment's
element and a constant count, 4 call, 5 loop, 6 SSE loop (`CgiXmmLoopForBlockIntrin` 10154110). It asks the `CgiGcpu..WorthIt` routines
with the size class, the size and the smaller alignment of the two sides.
Thresholds read 2026-12-23: size class (`CgiGcpuClassifyMemBlockType` 10153800): 0 -> 5, up to 0x80 -> 1, up to 0x84 -> 2, up to 0x10000 -> 3.
SSE moves (`CgiGcpuMemcpyBlkMovAlignedXMMUnrollWorthIt` 10153860): alignment at least 16, class 1..4, fewer than 10 pieces for speed, fewer
than 4 for size. Plain moves (`CgiGcpuMemcpyUnrollWorthIt` 101af150, `CgiGcpuMemsetUnrollWorthIt` 101ae970): class 1, alignment known, pieces =
size / alignment, or size / 8 where `CgiGcpuBlockIntrinBreakAlignOracle` 10151930 (not read) allows it; the same limits 10 and 4. Probe `blk1.cpp`:
a struct assignment and a memcpy of n bytes give the same pieces; memset of u4* with 72 and 80 bytes is a (tail) call.

## 37. When two memory accesses may pass each other (scheduler and about 50 other callers)

**37.1 The test.** `DagBuildGraph` 100e29e0 -> `DagMakeAntiOutputDeps` 100e4e10 -> `DagChkMemrefDefs` 100e1450 (against earlier
stores) and `DagChkMemrefRefs` 101bdbc0 (against earlier loads) -> `ItfPartialInterf` 100ddb70 -> for two accesses through a pointer
`ItfPasInterf` 100de4f0. An access carries an index (leaf +0x28): 1 everything, 2 nothing, 3 only itself, below TLS+0xec48 a points-to
set, from there on a NUMBERED access (16 bytes in the table TLS+0xec1c: set, base number, size, offset). Two numbered accesses with
the same base number whose ranges do not overlap are independent. Everything else falls back to the sets and to the type
(pointer or not, `ItfIndirPasIsPtr` 100e5280): with one parameter as the origin of both that means dependent, the order stays.

**37.2 Who has the same base number.** `MapPointsAtSets` 100541f0 (called by `ItfBuildInterference` 10052840, in front of the optimizer)
asks `GetShapeAndOffset` 10055b00 for the address as text, split into a constant offset and the rest; per points-to set equal rest =
equal number. The walk goes through conversions, additions, subtractions, products and through compiler temporaries (leaf kind 1, op
0x4fb, with a definition link +0x18). It stops at a NAMED variable (leaf kind 2, op 0x4fc): that one is written as S<number>, its
definition is not looked at. More than 0x5f accesses in one set, or a text longer than 0x1ff: no number. Records: `shape`, `pasrec.py`.
- `*(T*)(p + 4)`, `p->b`, `d->v.x[1]` with p, d named: base S<p>, offset 4. A plain copy `q = p` is replaced before this pass: same base.
- `q = p + 4; *(T*)q` with q named, or the `this` of an expanded member function on a member (`v(b)` in a constructor): base S<q>. Between
  q's accesses and p's accesses the scheduler keeps the order of the source.
- A struct copy, `memcpy` and single field copies through one pointer: one base, any order.
**37.3 Inverse.** Two accesses of one object, not overlapping, that the scheduler would have exchanged and the game has not: one of
them goes through a named pointer to a member (offset not 0), or one of them is volatile. The member pointer is the usual case: a copy
constructor, `operator=` or constructor of a member. Alternatives `base` (rcread.based) and `chain` (rcsched).
**37.4 Without search (`rcsched.locks`, called by `rcread.lifted`).** The first text is compiled once; the pairs of accesses that the text and the
game have in one order and our code in the other (`passed`) are exactly the ones the overlap test let pass. One of them gets a named pointer to
its address (`held`), or a run of neighbouring accesses one pointer to the object they form (`heldrun`), all candidates in one batch, up to four
rounds; the pointer must not be a plain copy (offset 0: `GoptOptimizeBlock` replaces it in front of `MapPointsAtSets`). Measured on the first texts
that differ in registers or order only: 887 functions, 92 more exact (85 by a named pointer, 2 by volatile, 5 by moving a line), 39 more with fewer
rows. The offset at which the member object begins stays open where only one access is held.
The opposite change (`freed`): two accesses in the game's order need NO own base number, while the text has a named address: they are written
through the pointer the address was made from. On the 701 texts left: 8 more exact, 40 with fewer rows. An address `p + C` kept in a register is
a named variable by default: of 209 functions 80 are exact with the name and 29 with the sum written at every use, never only with the sum.

## 38. One return statement or several, repeated tests: what the copies of an exit say (agent exi, 2026-12-23; merged)

**38.1 Order of the passes that make, copy and merge exits under /O2** (read; probes `p/a.cpp`, `p/b.cpp`, `p/m.cpp`, `p/t.cpp`)
1. `FgEarlyTailDup` 1016b3f0, in front of register allocation. Only when NOTHING else jumps to the function's exit, so only when
   all ways go through ONE last return block (a4: `z: return 0;` followed by another return is not copied; a8, c3 are). The block
   holds 1..2 instructions, no call, ways * instructions <= 8, no way ends in a switch. A conditional way gets a block of its own.
   `return constant` and `return variable` both count 1.
2. `MscShrinkWrap`: a register that only some ways need is saved and restored on those ways. ONE way out of the region: the restore
   goes there and that end is merged with the others in front of the value. Two or more ways out: one shared restore, which gives
   `value; restore; epilogue` beside `value; epilogue`. It needs no loop (c1..c4).
3. `FgDoLateFlowOpts`: `FgTryTailMerge` 100b6d60 (a jump's tail against the block that falls into the target, any size), then
   `FgTryCommonTailMerge` 100b4d10 / `FgDoCommonTailMerge` 100b4e10 (pairs of jumps to one label): merged only when one copy is a
   WHOLE block (`FgTailMergeWithoutCheck` 10197990) or the common part has more than 20 bytes. So `return c;` standing alone behind
   a test never survives as a second copy.
4. **The late copying routine is `FgCodeMotion` 10048d90, second loop.** Every unconditional jump whose target stretch, up to
   the next unconditional jump or `ret`, is at most 20 bytes gets a copy of the stretch. Conditional jumps and the way that
   falls in keep the original. A jump to the next instruction is removed first. (0x141cddc40.)
5. `MscClean` drops `xor rax,rax` behind `test rax,rax; je`, for 8-byte values only (d1..d4, e6). It stays for 4 and 1 byte.

**38.2 Rules from the bytes** (`rclow`; every option "0" = off; all are defaults)
| option | mark in the bytes | reading |
|---|---|---|
| exk | a copy that is a bare epilogue directly behind a `ret` | a return of its own: it held the known 0 (4, 5) |
| exr | all ends return one value, restore different registers, and a restore set occurs twice or the value comes from different registers (`sole`) | one statement (1, 2) |
| exb | a conditional jump BACK to a block that ends in a return and lies in no loop (73.6; at first only blocks that hold nothing but the return) | own return there, merged as a whole block (3); the layout is a reverse post-order, a shared end stands behind its ways |
| exo | a shared epilogue is reached by a way on which a test makes the returned variable a known constant | one statement that returns the variable |
| exv | a bare epilogue directly behind a `ret`, function read as void | not void: the value is in rax |
| exm | a way into the return block ends with a definition of the register X that `mov rax,X` there hands over | one statement that returns a variable |
| exn | the returned variable can only be a constant at a return, but is handed over from a register (`mov eax,ebx`) | all ends are one statement: a return of its own builds the constant (`xor eax,eax`; m2, m3) |
| exw | the way out of a test that does not return reads the same variable | the return keeps the variable, no web of its own |

Fresh sample (3,500 random functions, seed 977, final code, `run/allopt.py`): all nine options together change 124 functions,
**exact 45 with, 6 without, none lost**, fewer rows 90, more 16. Together with a first sample (3,500, seed 151; exb, exr, exm and exn
were tightened on its failures, those functions were measured again with the final code):
| option | changed | exact with / without | fewer / more rows |
|---|---|---|---|
| exk | 35 | 20 / 0 | 35 / 0 |
| exo | 63 | 27 / 5 | 36 / 18 (of the 18, 16 are exception funclets of 38..55 bytes, one row each) |
| exv | 15 | 8 / 0 | 13 / 0 |
| exr | 30 | 6 / 2 | 19 / 4 |
| exw | 10 | 5 / 0 | 9 / 1 |
| exm | 18 | 4 / 3 | 12 / 2 |
| exn | 19 | 0 / 0 | 9 / 2 |
| exb | 23 | 0 / 0 | 5 / 1 |
| thr | 22 | 0 / 0 | 20 / 1 |

Limits put on after the first sample: exb not when a loop leads to the block; exn not when another end builds its constant in rax;
exr counts ways (jumps to a block that only returns), not copies.

**38.3 The mark for known ways (axis `thr`; 26.5, 30.5).** A test `v == c` that is all its block does, entered by two or more ways,
that repeats the test at the end of block P, where P dominates it and nothing sets v in between: nested under P the outcome would be
known on every way and the test gone. It is still in the bytes, so the two tests are separate statements (`if (v) ..  if (v) ..`,
begin() and end() of an array) and the way that jumps past the second one led to it (`Lift.meets`). Probe t8 (two statements: the
second test stands behind the loop) against t9 (nested: the test is gone). Everywhere else the source left on that way. `thr=0` never,
`thr=1` always. On the list the mark was found on (runs/low/startax.json, 345 functions with such a way): changed 28, better 24,
worse 1 (0x140b22280, by one row), no difference 3; 12 functions that want `thr=1` are not caught. On the
two random samples: 22 changed, 20 better, 1 worse (0x14134d8b0), none exact because of it alone.

**38.4 Corrections**
- 26.1: `FgEarlyTailDup` does nothing when any other return statement jumps to the exit.
- 26.2: `FgReturnValueMerge` 1019d8f0 runs only when the optimise-for-speed flag is 0, so not under /O2 (read, not probed).
- 11: shrink wrapping also happens in functions without loops (c1..c4).

**38.5 Open**
- Copies whose stretch from the value to the `ret` is longer than 20 bytes, in a function with several return blocks, cannot come from 1
  or 4 and should be separate statements (0x140743a00: 14 rows as one statement, 0 as several). Not implemented.
- 0x14073ca90, 0x140545ee0 (2 rows), 0x14063b0a0, 0x140dde180 (3 rows): exits right, a register choice is left.
- 0x1416134a0: exr is right about the ends (three `movzx eax, sil`) but the text has more rows (23 against 16): the variable gets two webs.
- exo on exception funclets (0x1429796c2, 0x142984450): a void funclet is read as returning rax; one row more each.
- exn, exm and exw have no probe that isolates them: m1..m7 did not produce their marks. The evidence is game functions compiled both ways.
- Equal endings that are not returns: no rule. The five functions of the group are exact through the rules above.

## 39. Addresses and constants kept in registers (agent kep, 2026-12-23; merged)

**39.1 A saved register that is never used is a pointer variable** (option `van`, default "25"; `rckeep.empty`, `rckeep.objects`).
`p = b + C` with several readers has a register of its own while the allocator runs. Behind it `PpSsaLea` 1008d760 takes the `lea`
out when (a) every reader is the base or index of a memory operand, another `lea`, or a plain register move of 4 bytes or more,
(b) b still has its value at every reader, (c) b is not the stack pointer; with more than one reader the bytes of the longer
displacements are weighed against the `lea`. The readers become `[b+C+d]` and `lea r,[b+C+d]`: the same instructions as for the
address written out, but the function still saves and restores the register. 330 of 8,000 functions (4.1 %) have such a register.
- Explained without a variable (`rckeep.twice`; the 76 exact ones): the address b + C is written, and written again or used as the
  place of an access behind a call that lies on every way there. The common subexpression has the register. Typical:
  constructors that hand `this + C` to a base constructor and store the vtable at `this + C` later.
- Otherwise a pointer to a member object: its address is used on one side of a call, its address or fields on the other. A
  pointer that is only read through is folded into the operands before the allocator (`AddrModes` 10062620) and leaves nothing:
  the bytes are the same with and without it. The same holds for one single use (28.2).
- Which object: the references in the order of the text; a new object starts when one lies in front of the current start or 25
  bytes and more behind it, or when a callee comes back at another place (a second object of the same class). The extent is not in
  the bytes: 17, 33 and 64 are the other values of the axis `van`.
Probes k1.cpp: f01 two addresses written out: no register; f02 f06 f07 pointer, address used over a call: rbx saved, not used;
f03 f04 the same address twice, pointer or written out: the same bytes; f05 only fields: no register; f08 f09 the address itself
is stored: the `lea` stays; f10 one use: no register; f11 expanded constructors with `this` = &member: rbx saved, not used.

**39.2 A zero in a register for one store** (option `mset`; `Lift.zeros`, `Lift.cleared`). `CmdIdentifyImmedCandidates` 10067bc0
passes over operations of less than 4 bytes and, except in plain moves, over constants that fit into 8 bits (not said in 29.10).
As probed: a zero gets a register from two stores of 4 or 8 bytes on, one alone keeps the constant (5 and 500 keep it for two as
well); byte stores alone never have one, they take one that is there for a word; a 2-byte store always goes through a register. So
`xor r,r; mov [m],r` with r volatile and no other reader, or with byte stores only, was not `x = 0`: it is the operand that
`CgiMemset` 10153e30 makes: `memset(&x, 0, n)`, or `x = T()` for a struct without constructor. In a callee-saved register it is a
variable that is zero on this way: left alone. Probes k4.cpp, k5.cpp, k6.cpp.

**39.3 `xor eax,eax; cmp; setcc al; ret`** (option `wide`; `Lift.widened`, `rckeep.truth`): the comparison was made as int and
narrowed: `return a == b` of a C++ function with result `bool`. `(u1)(a == b)` in a function returning a byte has no `xor`. The
cleared register also serves as the zero of the comparison (`cmp [m],al`). The text gets the return type `bool`, other returns
`true` / `false`; when another return hands on a byte that is no constant, nothing changes. Probes k3.cpp g1..g5.

**39.4 `xor r,r; cmp; cmovcc r,s; test r,r; jcc`** (option `csel`; `Lift.settles`): with an `if` around the assignment
`GoptConstantFoldCompareBlk` 101119f0 leads the way that keeps the zero past the test. The test is still there: `cc ? s : 0`
(`p->type == 65 ? p : 0`, an inline function with ?:). Probes k3.cpp g10 / g12 against g11 / g13.

**39.5 `lea r,[b+i*S+C]` in front of its only access** (option `unf`; `Lift.unfolded`, `Lift.hold`): `GoptSingleUseCopyProp`
1010c770 and `AddrModes` would have put the address into the operand. It had a second reader then, most likely a test of the
pointer that went later. Written as `p = p ? p : p`. Probes k7.cpp u1..u4.

**39.6 `mov rax,[m]; lea rcx,[rax+C]; mov [m],rcx; ret`** (option `inc`; `Lift.stepped`): without a reader of the old value this is
`add [m],C`; with the new value as result the sum is made in rax. The lea into another register keeps the old value: the
function returns it (`return p++`). Probes k7.cpp i1..i3.

**39.7 A dead store that is still there.** `GdfInstrLiveDead` 100a0490 takes a store out when a later one in the block covers it and
nothing between them reads it, calls, or is volatile.
- With a store between them (option `over`; `Lift.overwritten`): that one was volatile (two vtable stores around `refcount = 1`).
  Probes k7.cpp o1 / o2.
- Next to each other in front of `ret` (option `late`; `Lift.latedup`): the second store is the copy `FgEarlyTailDup` 1016b3f0
  made of the short block in front of the exit, after the dead stores had been looked for. The text jumps to the other way's store.
  No probe reproduced this copy (k8.cpp t5, t6); the evidence is 0x1420d1a30, 0x1420d1bb0, 0x142255af0 (exact).

**39.8 `lea r,[i*S]` in front of a loop, `add r,S` behind `inc i`** (option `iv`; `rckeep.product`): r is the variable
`LoptStrengthReduce` 1015e900 makes for the product i * S; `LoptInsertIVUpdates` puts its step behind the step of i. The source has
the product at its uses (`t[i]` with a base that is loaded again in the loop); a variable of the source starts with `mov; shl`.
Probes k8.cpp j3 (product) against j4 (own variable): the start stands behind / in front of the loop test.

**39.9 Not in the bytes.** The alternatives `keep` stay in the search: where one `keep` was the whole chain (0x140779cb0, 0x14000d3a0,
0x14085ecf0, 0x141159eb0, 0x140a6b390, 0x140a9b850, 0x140d44f70) no register shows the variable, only the order of independent
instructions differs: the variable changes the input order of the scheduler.

**39.10 Measured** (first texts, 7,200 random functions, seeds 71 72 73; each option against itself switched off):
`van` changed 100, exact with 54 / without 14, fewer 50, more 5, lost 1 (0x1427f2460); `iv` 255, 32 / 15, 19, 0, 0;
`unf` 15, 12 / 0, 13, 1, 0; `wide` 9, 6 / 0, 9, 0, 0; `inc` 5, 5 / 0, 5, 0, 0; `mset` 23, 5 / 0, 22, 0, 0; `late` 10, 5 / 1, 8, 0, 0;
`csel` 8, 2 / 0, 5, 3, 0; `over` 10, 2 / 0, 6, 1, 0. Of 29 functions whose search chain used `address` 19 are exact at the first text
(before: 0), of 32 with `keep` none (before: none).

## 40. One variable or two, a value held or read again (agent var, 2026-12-23; merged)

Code: `rcvar` (class `Rules`, a base of `rclow.Lift`), five call sites in `rclow`, the one-byte objects in
`rcil2c`. Every rule is a default; `NAME=0` switches it off. Tests: `run/ruletest.py N SEED OUT`, `run/lst.py ADDR ..`.

**40.1 What the bytes do NOT show: one variable or two.** (Corrected in 79.1: with a commutative operation and a computed operand they do.) A variable updated in place and a new variable give the same bytes,
because the optimizer splits a variable into its webs before anything is coloured. 39 single `own w v` forms on the functions
that the search had closed with an "own" link: 38 keep the number of rows, 1 changes it (0x1416ad2e0 39 -> 17). 30 `unshare` forms:
28 keep it, 2 change it (0x140859f80 1 -> 0, 0x14168e930 26 -> 28). Chains of the search that can be replayed on the present first
text without the own / unshare link: 10, and all 10 are exact (`run/chain.py`); the other chains name variables or steps the
present text does not have. These links rode along in the chains; the step that solved was another one
(`result = (s1)0`, `flag v1 do {, share`, `part return`, `head`). There is no default to gain here, and the two alternatives can
go to the end of the search order.

**40.2 `pcopy`: the copy of a parameter at the entry.** `GoptLocalCopyPropagation` 100623b0 (and the available-copy lookup
`GoptFindCopyValue` 1005b2e0) replace a read of `old` by `a` while `old = a` still holds. A copy at the entry that is READ WHILE
the parameter register still has its value is therefore no copy of the source: it is the parameter in its saved register, and
the variable written later in the incoming register is the new one (`v = a`). A copy read only behind the update is a variable
of the source (`old = a; a = ..`). Not applied when a definition of the parameter is `a = a` (parallel move of a tail jump).
Probes `copy2.cpp`: `pk_new` reads rbx right behind `mov rbx, r8`; `pk_old` goes on reading r8. `copy1.cpp`: `pc_old`, `pc_new`.

**40.3 `stay` and `reread`: value made before the store, loads written again.** `NColSubsumption` 1009ab40 joins `d = s` only when
neither side is changed while the other one lives. `movsxd rcx,[n]; mov rax,rcx; shl rax,4; ..; inc ecx; mov [n],ecx` keeps its copy
because the address was made BEFORE `n = n + 1` took the last life of the loaded value; with the address behind the store the
update is `lea ecx,[rax+1]` and there is no copy. `stay`: a compound value is not carried behind a store to the place its
loaded operand came from. `reread`: a loaded value whose place is updated from it is written as a load at each reader, as long
as the place stands (stores that may alias, effects and changes of the address end it). Probes `copy1.cpp`: `st_before` and
`st_post` have the copy, `st_var` and `st_behind` the `lea`.

**40.4 `field`: a place in memory carried round a loop.** A variable set by loads of one place and by values stored there at once is
that place when the bytes copy the new value into the loop register (`lea ecx,[r8-1]; and ecx,r10d; mov r8d,ecx; mov [m],r8d`): the
shared value is a temporary of its own that a copy joins to the carried one. A variable of the source is updated in place
(probes `copy2.cpp` `fl_var`: `dec r9d; and r9d,..`; `copy1.cpp` `fi_var` and `fi_mem` are the same bytes when nothing in the loop ends
the known value, so without the copy the rule does nothing). The five functions of the census go from 13 to 2 rows and to 0
with `ret=value`.

**40.5 `hcopy`: parameter with its address taken.** It lives in its home cell; a call ends what is known about the cell. Its value
used behind a call out of a register is a variable `k = a` from the entry. Probes `copy1.cpp`: `ho_par` reloads
(`mov edx, a$[rsp]`), `ho_var` keeps rbx; `ho_near` and `ho_nearv` (no call between) are the same bytes. What is left in the largest
family (7 rows, 0x142554950) is the order of the frame cells.

**40.6 `indvar`: index and moving address.** `LoptStrengthReduce` 1015e900 makes `t = i * S` in front of the loop and `t += S` next to `i += 1`.
A variable that starts at an expression linear in the start of the index and moves by the same factor is that temporary: the
source has `base[i]` only. Probe `fnd.cpp`: five natural forms of a search from a start index (for / while, limit in a variable
or not, break or condition) all give the bytes of the 71-byte family (0x1401025c0 ..). `rcloop.counted` did this on the text as an
alternative; here it is a proof on the statement list. Tried and dropped: the same for a pointer that starts at a base with
the index at a constant (`p += 24`): no row changed in 95 loop functions.

**40.7 `truth`: width of a returned comparison.** `QuesTrySetCCPattern` 10045940 writes the setcc into the low byte of a temporary of
the RESULT type and, only when that type is wider than one byte, puts `t = 0` in front of the comparison. The temporary then
interferes with the operands of the comparison (they keep out of rax; a call result is moved away first), and a comparison
of memory with 0 uses it. 4 bytes: `return a == b;` in a bool function, `a == b ? 1 : 0`. 1 byte: `(u1)(a == b)`, `? true : false`,
`if (a == b) return true; return false;`. Same bytes when both operands are untouched parameter registers: then the text is left alone.
Probes `sel1.cpp`, `sel2.cpp`, `w1.cpp`.

**40.8 `swaps`: a stopover is no argument.** `mov r8,rdx; mov rdx,rcx; mov rcx,r8` in front of a virtual call exchanges two arguments; r8 is
not a third one. Had it been one, the parameter would need a second copy (`arg1.cpp`: `mov r8,rdx; mov r9,rdx; ..`). Only for a
parameter still in its register that is overwritten between the two moves; loaded values and constants may well feed two
arguments from one register (`rs`, `cst2`, `same2`).

**40.9 `tags`: objects of one byte.** `xor eax,eax; movzx edx,al` or `mov r8b,1; movzx edx,r8b` hands over an object of one byte (`Tag()`, a class
around a bool); a byte constant is set in the argument register itself. Probe `byte1.cpp`.

**40.10 Measured** on 7,000 random functions of 24 to 900 bytes (3,500 with seed 901, 3,500 with seed 902). All rules together, final code,
over the 318 functions whose text they changed: exact 191 with, 133 without (+58, 0.8 %), no exact function lost; 3 functions have
more rows (0x1414e6090 52 / 34, 0x1420a6700 91 / 83, 0x141d819b0 30 / 21). Single rules, as measured in the two runs:

| rule | changed | exact with / without | rows fewer / more | exact lost |
|---|---|---|---|---|
| `pcopy` | 40 | 14 / 9 | 5 / 3 | 0 |
| `stay` | 14 | 10 / 0 | 12 / 0 | 0 |
| `reread` | 231 | 141 / 131 | 18 / 3 | 1 |
| `field` | 10 | 0 / 0 | 10 / 0 | 0 |
| `hcopy` | 15 | 1 / 0 | 9 / 0 | 0 |
| `indvar` | 11 | 9 / 0 | 11 / 0 | 0 |
| `truth` | 16 | 14 / 0 | 16 / 0 | 0 |
| `swaps` | 3 | 0 / 0 | 3 / 0 | 0 |
| `tags` | 13 | 5 / 2 | 7 / 0 | 0 |

Two faults seen in the seed 902 run were corrected afterwards (sign of a load written again: the one lost function 0x14259baa0; `pcopy` on
`a = a`: both functions with more rows), and the 318 functions were compiled again with the final code. `indvar` was written after the
seed 902 run had shown its family (it does not appear in that run); its row is seed 901 only. A third and fourth seed were queued and
did not get their turn.
`stay` and `reread` belong together: each alone leaves the eight-row family unchanged.
Functions of the search with an own / unshare link that are exact at the first text: 3 (0x1409c4f60, 0x140aff170, 0x1411c7aa0) against 2
without these rules; the last one is new.

**40.11 Census** (first texts of 8,000 functions, seed 31; 300 functions whose rows differ in the number of register copies, 210 groups;
44 more are exception funclets, which cannot be compiled alone)

| n | place of the copy | examples | now |
|---|---|---|---|
| 15 | place in memory carried round a loop | 0x140deb520 0x1424ab2e0 0x1404b4210 | `field`: 13 -> 2, 0 with `ret=value` |
| 11 | operand of the last comparison kept out of rax | 0x140560c10 0x141117090 0x141184530 | `truth`: 0 |
| 8 | in front of the update of a count | 0x1414f8f20 0x1414e1090 0x141964af0 | `stay` + `reread`: 0 |
| 8 | loaded pointer copied in front of a call argument | 0x141b752c0 0x1401950e0 0x1403d4d90 | open, 9 forms tried |
| 7 | parameter at the entry, updated later | 0x142136db0 0x1421d9d80 0x1420caa90 | `pcopy`: 0 |
| 6 | parameter with its address taken | 0x142554950 0x1425283c0 0x1407a2830 | `hcopy`: 13 -> 7, frame order left |
| 9 | extra copy in ours: one argument too many | 0x14251f4e0 0x140401180 0x1413a9530 | `swaps`: 0 (1 in the 0x1413a9530 group) |
| 4 | call result moved out of eax | 0x140386e60 0x142728180 | `truth`: 0 |
| 6 | `mov eax,ecx; and eax,1fh` (value kept beside its masked part) | 0x1423b9d80 0x1422407a0 | left to the copy "kep" |
| 4 | object of one byte | 0x141ac3e50 0x1403f6ce0 0x140e627d0 | `tags`: 0 |

**40.12 Open.** The 0x141b752c0 group: `mov rax,[m]; mov rdx,rax; mov r,[rax+500h]` in front of a call; every form tried puts the load straight
into rdx, the best has 5 rows. Rest of the 0x142554950 family: order of the frame cells. The remaining groups have at most five
functions each.

## 41. Same instructions, other order (agent ord, 2026-12-23; merged; the overlap test itself: 37)

#### What decides the order
`Schedule` 100bf7e0 works per block: `DagBuildGraph` 100e29e0 makes the edges, `SchComputeStaticPriority` 100e65c0 the
key (B, L, number of successors, height, C), `SchAddToReadyList` 100e5ea0 / `SchSelectInstrs` 100e5600 the picks; equal
keys go by the original position. `rcord ADDR` prints the first differing pick of every block with the reason: `waits`
(the game's pick still has an unpicked predecessor in ours), `tie`, `prio L|B|nsucc|height|low` (ours has the higher key),
`late ..` (the game's has the higher key but came too late), with the block's graph and every operand's alias class.

Memory edges are decided on alias classes, not on types: `DagChkMemrefDefs` 100e1450 / `DagChkMemrefRefs` 101bdbc0 ->
`ItfPartialInterf` 100ddb70 -> `ItfPasInterf` 100de4f0. Two operands are proved apart by offset when their classes come
from one group with one value number. The groups are made in `MapPointsAtSets` 100541f0 from the SHAPE of the address
(`GetShapeAndOffset` 10055b00): a string over single-definition symbols, constants, + - *, and a constant offset kept
apart. Same string = same base value, then the offsets decide. An address through a symbol without one plain definition
has no shape. Volatile operands are always chained, in statement order.

#### Census (first2.json, 8,000 first texts, seed of the brief; 177 order-only misses)
First differing pick, before the rules: waits load / register move 33 (30 of them the array push below), prio L store /
load 8, prio L move / load 6, tie load / load 7, waits load / load 8, other groups 4 or fewer. A pure tie of two equal keys is
13 of 177: in most cases the order follows from the registers (allocation) or from an edge, not from the statement order.
Of 1,161 near misses with 1-8 rows only 71 have a part in another order.

#### Rules
**rpast** (default, `rpast=0` off; `Low.passed`, `Low.leftover`). `NColor` 10066390 hands out rax first. A short-lived value that a plain
mov / lea / movzx puts in rcx, rdx, r8-r11 at least one instruction after the last touch of rax, while nothing touches rax
on any way to the exits (no call, no tail jump, no fixed-register instruction in the block), shows that rax was still
taken: the function returns what lies there. Probe run/p1.cpp `push_ret` (index returned: `mov rcx,[rdi]; mov edx,eax`)
against `push_void` (`mov edx,eax; mov rax,[rdi]`) and `push_ret_early` (constant returned: as void).
4,500 functions, seed 103: changed 53, exact 49 with / 0 without, fewer 52, more 0. 5,000, seed 101: 74, 47 / 0, 64, 2.

**carry** (default, `carry=0` off, `carry=all` without the evidence; `Low.carry`). A variable whose every definition loads place M or is stored to M at
once is M itself, carried in a register over the join (`SsaPartiallyAvailable` 1008e6e0 -> `SsaMarkInitialUselessPhis`
1008e730, `SsaMarkWebsOfUselessPhis` 1008e770, `SsaGoptPartial` 1008eb30, `SsaPotentialPRE` 1008ee20: a phi all of whose
arguments have a value stays, reads of M become reads of the phi). Evidence demanded: the value is computed in one register and copied
into the carried one. Probe `last_member` (`lea r8d,[rax-1]; and r8d,r9d; mov eax,r8d`) against `last_var` / `last_mix`
(`dec eax; and eax,r9d; mov r8d,eax`). 4,500, seed 103: changed 14, exact 13 / 0, fewer 14, more 0. Without the evidence
one exact function is lost and 3 get more rows.

**sched** (alternative, OFF by default, `RC_SCHED=1` on: it adds nothing inside the search, see below; rcsched, called in rcread.search behind `hot`). Pairs game and own instructions, takes the places where
the pairing goes back, names the two statements by the memory operand (offset, size, direction; the listing's line only
as second choice) and proposes: text has the order the other way round -> a in front of b / b behind a; text already has
the game's order, so ours let b overtake a -> the stores between them volatile (`chain`: the two, the range, the stretch).
Probes `tie1` / `tie2` (ties go by source order), `ser0` / `ser1` (volatile stores keep their order), `same_base`,
`diff_base`, `idx_base`, `two_defs`, `loaded_var` (load passes the stores / does not).

| set | exact at first | sched, repeated | all moves by up to 3 lines, one step |
|---|---|---|---|
| 177 order-only | 30 | 36 (2.2 compiles, 0.15 s each) | 38 (19.6 compiles, 0.31 s) |
| 71 near misses | 0 | 2 (1.7) | 4 (4.2) |

First texts only, no search: together 47 against 42 for the moves alone.

Inside the whole reader (grp, 4 s, 32 order-only + 32 near misses with 1-8 rows): 44 exact without, 44 with, the same rows
in all 64; 19,709 against 20,409 texts. The `chain` cases (140a40d40, 142658e70, 14266df40, 140633bd0, 14227c720, 1427d9950) are solved by
the existing kinds `keep` and `address` too, in 57-116 texts: `p = a0 + 16` in a variable of its own and the stores
through p. So the order kept by the game does not prove a volatile member; the address of a sub-object in a variable gives it
as well, and that is the more natural reading (a member's inlined constructor). A `chain` solution must not be read as "volatile".

#### Traps
- The line numbers in a /FAsc listing do not name the statement of an instruction after the scheduler: the line records
  keep their place between the instructions and the instructions move over them (14227c720: the store of line 5 stands
  under line 15). `rcread.hot` uses them; as a neighbourhood that is good enough, as a name of the statement it is not.
- rcord's tuple list is one or two off the instruction list in about 37 of 177 functions; these have no reason in the census.

## 42. The other projects as a test set (rcext; agent ext, 2026-12-23; merged)

Eleven open-source projects compiled with cl 17.00.61030 x64 (/O2 /Gy /GS- /MD /W0 /Z7 /EHsc /GR) are readable by the same reader.
Every function there has a known source text, and the compiler's own lists of it can be captured.

#### Interface

| call | what it gives |
|---|---|
| `rcext.use(project, rec=None)` | the reader reads this project; `use(None)` goes back to the game. `rec=False` withholds the debug records (names and prototypes), the state of 83 % of the game sample. Sets RCEXT / RCEXT_REC in the environment, so worker processes switch by themselves |
| `rcext.functions(project, kinds=("own","lib","gen"))` | [(address, size, name)]; own = file of the project, lib = STL / CRT header, gen = written by the compiler (deleting destructors, dynamic initialisers ..); exception funclets are left out |
| `rcext.info(address)` | name, decorated name, size, kind, file, line, object file |
| `rcext.source(project, address)` | (file, first line, last line, text of the definition) or None |
| `rcext.unit(project, address)` | (source file, flags with include paths and defines) |
| `rcext.truth(project, address)` | {"first", "opt", "rows", "err", "text", "src", "flags", "name"}: the list at the start and at the end of GlobalOptimize, captured from a compile of the source file |
| `rcext.truths(project, addresses, ..)` | the same for many, each source file compiled once |
| `python run/firstx.py PROJECT\|all N SEED OUT [rec=0\|1\|both] [kinds=..] [MIN MAX]` | first for projects; addresses are written "project:0x.."; clus and missclass read the file unchanged |
| `python run/xmiss.py PROJECT ADDR [opt] [rec=0]` | source, first text, rows, and the true list against the list of our text |
| `python run/xcensus.py OUT MAXROWS MAXN SEED FILE..` | the same differences for many misses |
| `python run/feat.py GAMEFILE EXTFILE..` | what the functions contain, share and exact share, game next to projects; difference forms more frequent in the projects |
| `python run/ehshare.py EXTFILE` | exact share by kind of unwind action |
| `python run/basecmp.py N SEED` | game first texts of this copy against the untouched start copy |

Switches, one per data source: `rcpe.image()` and `rcpe.cxx_handlers()`, `rcdec._kit_size`, `rcdec.variadic`, `rclow.iat`,
`rccmp.kit_symbols`, `rcsig.live_in` / `rcsig.variadic`, `rcbench.flag_sets_of`, `rcprint.truth_cap`; `pdbfull.get`,
`pdbfull._static_member` and the three tables of `devcalls` are replaced in memory while a project is in use. All test `rcpe.EXT`,
which is None for the game. The DLL is rebased in memory to 140000000h. Index: `local/ext_db/<project>.db`, built on first use (42 s for all).

#### Measured (seed 31, 350 random functions of 24-900 B per project, first text only)

Exact with debug records / with the records withheld:

| project | functions | exact | 24-32 | 32-60 | 60-120 | 120-300 | 300-900 | no text |
|---|---|---|---|---|---|---|---|---|
| bullet | 350 | 46.9 / 44.9 % | 90 / 86 | 72 / 71 | 63 / 60 | 13 / 11 | 2 / 2 | 13 / 17 |
| angelscript | 350 | 47.1 / 42.6 | 60 / 60 | 79 / 74 | 59 / 54 | 31 / 22 | 10 / 10 | 2 / 5 |
| recast | 350 | 36.6 / 36.9 | 82 / 82 | 64 / 64 | 54 / 54 | 25 / 26 | 1 / 1 | 7 / 9 |
| ogre | 350 | 46.9 / 43.7 | 67 / 56 | 79 / 77 | 38 / 34 | 10 / 10 | 3 / 0 | 1 / 1 |
| irrlicht | 350 | 41.7 / 40.9 | 88 / 88 | 63 / 63 | 52 / 49 | 15 / 15 | 4 / 4 | 5 / 7 |
| newton | 350 | 46.3 / 44.6 | 78 / 78 | 80 / 77 | 53 / 50 | 20 / 18 | 0 / 0 | 28 / 29 |
| box2d | 350 | 44.0 / 41.7 | 71 / 71 | 73 / 70 | 33 / 31 | 28 / 26 | 17 / 15 | 15 / 18 |
| squirrel | 350 | 42.6 / 40.9 | 80 / 80 | 85 / 83 | 48 / 43 | 34 / 33 | 6 / 6 | 2 / 2 |
| assimp | 350 | 46.3 / 42.6 | 92 / 77 | 75 / 68 | 42 / 40 | 9 / 9 | 0 / 0 | 6 / 9 |
| cegui | 350 | 50.3 / 48.0 | 92 / 92 | 61 / 58 | 45 / 40 | 55 / 54 | 5 / 5 | 4 / 9 |
| torque3d | 4 (all) | 25.0 / 25.0 | - | 1 of 1 | - | 0 of 2 | 0 of 1 | 0 / 0 |
| all | 3504 | 44.8 / 42.6 | 80 / 77 | 73 / 70 | 48 / 45 | 26 / 24 | 5 / 4 | 83 / 106 |
| game (first2) | 8000 | 57.8 | 82 | 86 | 70 | 26 | 5 | 97 |

With the game's class rates and the projects' size mix the game would have 54.5 %. By kind (with records): own 39 % of 2433, lib 42 % of 634,
gen 80 % of 437. One project's cell is a sample of 13 to 133 functions.

#### Where the projects differ from the game

- Two size classes are clearly worse: 32-60 B (73 against 86 %) and 60-120 B (48 against 70 %). Above 120 B the shares are the same.
- Functions with an exception table: 6 / 21 / 27 / 36 % of the functions in the classes 24-60 / 60-120 / 120-300 / 300-900; in the game 1 / 2 / 3 / 2 %.
- Scalar float code: 13 % against 3 % of the 60-120 B functions; exact 27 against 39 %.
- Loops: about as frequent, exact 28 against 41 % (60-120 B) and 18 against 20 % (120-300 B).
- Only registers wrong: 14 % of the 60-120 B functions (game 7 %).

Exact share by unwind action (`rceh.funclet`), projects and game: a local object with a destructor ("obj") alone 1 of 149 and 0 of 20;
a state without an action alone 0 of 73 and 0 of 8; pointer 55 of 118 and 20 of 34; member 43 of 73 and 1 of 1; body 28 of 108 and 11 of 41.

#### Forms, traced to the source

1. **State without an action = placement new with an empty matching delete.** The compiler keeps the state and the frame cell (-2) but has nothing to run.
   `rcobj.write` drops such a region ("none"), so the text has no exception table. Probe `run/none1.py` on assimp 140001e20: as read 9 rows; with
   a class-level `operator new(size_t, void*)` and an empty `operator delete(void*, void*)` 1 row (the name of the called constructor);
   without the delete 9 rows. A declared delete without a body gives the table too. Not wired.
2. **Copy of a pointer read again by the source.** `--p->q->n` and `p->q->f()` read `p->q` each time in the first list; the text holds it in a variable
   that then gets another register (squirrel 14000c290, 14000c860, ogre 140045330; 2-3 rows).
3. **Join of a conditional value.** `x = c ? 0 : a + a/2; if (x < n) x = n;` is read as two exits, one per value (vector growth, angelscript 14000c300; 22 functions, 9 rows).
4. **Empty class objects by value** (iterator tags, the wrapped allocator): an uninitialised byte is copied to the argument cell; read as a plain 0 (assimp 1400b13f0; 4 rows).
5. **`(p - q)` in elements, then times 8, used twice**: the source has a count and two products; the text has one product, which folds to `and -8` (angelscript 1400044c0; 5 rows).
6. **`max(a, b)` of floats**: compare written the other way round (box2d 140014d20: `ja` against `jb`; 9 functions).
7. **Float constants and float members stored as integers**: two neighbouring stores merged into one of 8 bytes, or the register that holds 0 lost (bullet 1400bae40, 140083630).
8. **Early return of 0 before a placement new** read as one `if` (recast 140013810; 4 functions, 3 rows).
9. **Parameter counted down in place** read as a new variable (vector constructor iterator, 140001350 in box2d; 4 functions, 3 rows).

No text at all, over all projects: parity condition of a float compare 31, `dpps` 18, high product 7, tail jump out of the function 4, address part 3, `adc` 2, others 1-2 each.

#### Not covered

- torque3d: only 5 functions of it were built (4 of 24-900 B).
- `source()` returns None for functions written by the compiler and for some made by macros or taken from OpenCL files; own functions found: 1398 of 1418 in a sample.
- Imports and undefined C functions have no prototype; undefined C++ functions get one from the decorated name.
- Exception funclets and adjustor thunks are not in `functions()`.
- One flag set per project (/fp:precise); the game's other sets are not represented.
- The variadic list of a project comes from the same scan as the game's; see below.

#### Side result: the variadic scan of rcsig

Of the 37 entries of variadic.json that have a high-tier debug record 23 are variadic with the right count, 1 has the wrong count and 13 are not variadic
(a fourth parameter whose address is taken looks the same); 14 variadic functions with a record are missing. A rewrite that also follows `mov rax, rsp`
homes found no further true one in the game and raised the wrong ones to 19, so it was taken out again.

## 43. Audit of the reader's rules: which routine each one inverts (2026-12-23, owner's order: verify in the compiler's code)
"read" = the branch was read in c2.dll and probed; "language" = follows from C++ or from "the optimizer computes nothing in vain", no decision of
c2; "probe" = compiled probes and measurements only, **not verified in the code**.

| rule (option) | routine | state |
|---|---|---|
| `keep` `rpast` `early` `zero` `rank` `hand` | NColDeterminePhysregAvail 10069570, NColPrioritizeCandidates 10184d70 | read |
| `np` `plain` `lone` `asc` `under` `fit` `small` | MdmFlagUnsafeForStackPackParams 10072750, ColorStackElements, MdmUsesOneParamHomeLocation 1008fc00 | read |
| `byval` `out` | LoFinalTryCallRetToJmp 1016cba0, LoCheckCallRetToJmp 1016cfe0 | read; WHICH parameter is by value: not in the bytes |
| `exk` `exr` `exb` `exo` `exv` `exit` `late` `tail` | FgEarlyTailDup 1016b3f0, FgCodeMotion 10048d90, FgTryTailMerge 100b6d60, FgTryCommonTailMerge 100b4d10, MscClean | read |
| `exw` `exm` `exn` | none found | probe; 45 functions of 3,500 changed, small effect |
| `thr` `pred` `vain` `cond` `csel` | GoptConstantFoldCompareBlk, LgZtripTest1 100496c0, SsaSearchCmovs | read |
| loops with a state change left alone | LgFindTryInLoop 10197380, GoptOptimizeLoopHelper 1015c4c0 | read |
| `idx` `iv` `indvar` `rep` `field` `carry` | LoptStrengthReduce 1015e900, LoptScalarReplace 1015a0d0, SsaPartiallyAvailable 1008e6e0, SsaGoptPartial 1008eb30 | read |
| `pcopy` `hcopy` `stay` `reread` | GoptLocalCopyPropagation 100623b0, GoptFindCopyValue 1005b2e0, NColSubsumption 1009ab40 | read |
| `van` `unf` `over` `mset` | PpSsaLea 1008d760, GoptSingleUseCopyProp, GdfRemoveDeadStores, CmdIdentifyImmedCandidates 10067bc0 | read |
| `truth` `wide` | QuesTrySetCCPattern 10045940 | read (`truth`); kep's `wide`: probe |
| `vol` `vt` `split` | PpSsaCombineStores, SizeOpt 10143160; a load nobody reads would be deleted | read / language |
| `set` | btopt (switch lowering, 32.1) | read |
| `str` | CgiLowerIntrin 10151f20, CgiStringLengthMain 10150660 | read |
| `cross` | FgCrossJumpRemove 100b58e0 (§44.2) | read, traced |
| `sink` | FgTryHeadMerge 100b4540 (§44.3) | read, traced |
| `rb` | LoReturn 1018d940 (§46.1) | read |
| alternative `sign` | GrgRewriteImmedAsReg 10188c00, Tuple::CmpLeafs, NColMdNoFoldBenefit 100cb140 (§46.3) | read |
| lock (rcsched.locks) | GetShapeAndOffset 10055b00, MapPointsAtSets 100541f0, ItfPasInterf 100de4f0 (§37) | read, probe |
| `result` in any flow (rcalt.leaving) | NColDeterminePhysregAvail 10069570 (§45) | read |
| `dep` `back` | SchmdBreakDep, SchmdDepIsBreakable, SchAddToReadyList 100e5ea0 | read |
| `base` / "address" | MapPointsAtSets 100541f0, GetShapeAndOffset 10055b00 | read (37) |
| `vret` `vcall` | none: every way of a function with a result has one | language; 820 of 855 and 36 of 37 recorded signatures |
| `rknown` | GoptConstantFold, GoptFindCopyValue | read; the family 0x1404f9190 contradicts it, open |
| `inc` `swaps` `tags` | none found | probe |
| `gs` `fork` | GS cookie; FgTryTailMerge / SsaSearchCmovs from older notes | probe |
| `ghost` `pin` | EhSyncWalk 10097d20, EhSyncCheckDead 10098880, EhSyncCleanDtor 10098b90, ItfProcessFunclet 10191810 | read |
| the other `RCOBJ_` rules | forms of the front end (c1xx is not decompiled) | probe |

## 44. Late flow changes (between the late optimizer and the scheduler)

**44.1 Where.** `dop2_FinalFlowOpts` 100486d0 calls `FgDoLateFlowOpts` 100b3550 with parameter 2, after `LateGlobalOptimize` 1007bac0 and in
front of `Schedule` 100bf7e0; the earlier call from the frame phase has parameter 0 and leaves out the merges. `FgDoLateFlowOpts` repeats
`FgDoLateFlowOptsOnce` 100b3600 until nothing changes, at most 17 times. One round walks the tuples:
- conditional branch: `FgRemoveRedundantJcc` 101c2520, `FgFixInvertedBranches` 100b4140, `FgFixJccToJcc` 100b4240; with parameter 2 also
  `FgTryHeadMerge` 100b4540, `FgTryLoopInversion` 100b48c0, `FgCompareMerge` 100b4910;
- plain jump: `FgAdjustJumpToExitGoto` 100b3fc0; with parameter 2 `FgTryTailMerge` 100b6d60, then `FgCrossJumpRemove` 100b58e0;
- label, parameter 2: `FgTryCommonTailMerge` 100b4d10, then `FgTryCommonHeadMerge` 100b2a00.

**44.2 `FgCrossJumpRemove` 100b58e0 (read, traced, inverted: option `cross`).** `jcc L1; r = X; jmp L2; L1: r = Y; L2:` with exactly one
instruction in each arm, same destination register and width, loses its jump:
- the FIRST arm moves in front of the branch and the branch is turned round, when neither its destination nor its first source is memory,
  it does not write what the branch reads (the flags) and its destination is not read by the second arm;
- when the first arm touches memory or writes the flags, the SECOND arm moves in front instead: it must not touch memory when the first one
  does, must not write the flags, its destination must not be read by the first arm, and the label L1 has only this branch;
- a first arm that could move but writes something the second one reads: nothing happens.
- Left alone: float class (type class 5), vector classes 0xc / 0xd / 0xe up to 16 bytes and the types 0xc020 / 0xd020 / 0xe020, opcode 0x51b,
  points-to operands.
The moved instruction stands directly in front of the jump, behind the compare; the scheduler may exchange it with the compare.
**Inverse.** `cmp; r = X; jcc L; r = Y; L:` (or `r = X; cmp; jcc L; r = Y; L:`) is an `if` / `else` with one assignment in each arm, not a value set
in front and overwritten. Behind the compare the reading is certain in scheduled functions only as far as the compare does not depend on it;
in front of the compare it is the more frequent one. Option `cross`: "" both places, "back" only behind the compare, "0" none; the axis tries the
others. Functions with C++ exception state are not scheduled: there the assignment stands directly in front of the jump.
Measured on 6,000 random functions (first text, no search): 118 have such a place; assignment behind the compare 57 functions, exact 1 -> 27;
in front of it 54, exact 18 -> 31; 4 worse (0x1411a37f0, 0x140eb4d40, 0x14041d820, 0x141b37a90). Typical source: a small-buffer container's
`(capacity & 0x80000000) ? local : heap`.

**44.3 `FgTryHeadMerge` 100b4540 (read, traced, inverted: option / axis `sink`).** Only when the branch target has this one way in: the instructions of both arms that are
equal (`FgMdInstrsMatch` 100b53a0) and ready at the head of their arm move in front of the compare when they do not interfere with it, else
between compare and jump when they do not write the flags. Mark: an instruction between compare and jump that overwrites an operand of the
compare. Conditions as read: the target label has this one reference and nothing falls into it (`FgOnePathToLabel` 100b4840); an arm ends at the
next label, block mark, call-free branch or after 30 tuples (`FgDagFindEndTuple` 100b6190); "interferes with the compare" (`FgTupInterferesWithCCSetter`
1016c070) = one defines what the other reads, or a flag definition that something behind it still needs. `Lift.sunk` pushes such a definition
back into both arms. Traced on the true sources (`headcen`): 24 functions, the merged instructions are argument loads, zero registers, a load
of the vtable, plain register copies. Only the case with the mark is certain (3,000 functions: 9 texts change, 3 closer, 0 worse). In front of
the compare the same code comes from `v = E; if (C)`: 87 texts change, 17 exact with the value left in front, 13 with it moved into the arms:
the value stays, the arms are the axis `sink=1`; plain register copies are never moved (the allocator's own copies, written out anyway).

**44.4 `FgTryTailMerge` 100b6d60 (read).** At `jmp L` with a way falling into L: equal instructions at the end of both ways are merged, in any
order the dependencies allow. A diamond whose arms only load argument registers in front of one call = two calls with merged ends (rule `fork`).
`FgCodeMotion` 10048d90: its first loop moves a block behind its jump target (`FgCanMoveCode` 10049530), its second one copies up to 20 bytes.

## 45. One variable for the result (allocator, any flow)

`NColDeterminePhysregAvail` 10069570 walks the lifetimes that hold a register: a value in rax that lives to the return keeps rax busy at every
point between its first definition and `ret`. Several `return X;` leave rax free in between; one variable `R = X; goto end;` ... `return R;` does
not. The bytes show it only through a neighbour that avoids rax. Alternative `result` (rcalt.leaving): the variable form for any flow, also with
gotos, loops and switches; solved 0x140c2a7f0, 0x1411561e0, 0x141351d20, 0x140243380, 0x14250f230 at once.

## 46. Small forms found by the vocabulary test (2026-12-23)

**46.1 Result of one byte** (option / axis `rb`; `Lift.retbyte`). `LoReturn` 1018d940 moves the value into the part of rax that the type of the
result has; a copy of a byte between registers is written `movzx`. So `movzx eax, r8; ret` in front of every return (r8 not al) = the function returns a
byte variable, not `(u4)v`. 8,000 random functions: 71 texts change, exact 21 with, 17 without; 2 exact only the old way: kept as an axis.
**Condition added (evening):** the byte form does not hold when a CONSTANT for that byte reaches the `movzx eax, r8` on one of the ways into it (set
in front, or known from `test r8,r8` / `cmp r8,imm` with je / jne): `FgEarlyTailDup` 1016b3f0 copies a short return to every way that knows the
value, and a byte result would have been written there as a constant. The one shared `movzx` says the value was widened first: a 4-byte result
(`Lift.byteway`). The 71 functions again: without such a way byte better 9, wide better 2, same 29; with one 1 / 15 / 15.
**46.2 A switch right behind a call** (§32.1): the chain's first `sub` / `dec` is a difference to the previous case, so a definition in front of the first
test belongs to the chain only when it is `x +- constant`; a call result tested directly is the operand itself (`Lift.link`).
At the END of a chain a `dec` / `sub` / `cmp` counts as the rest of a dropped case test only when neither its register nor its flags are read
afterwards (`Lift.wasted`); else it is a statement of the source (0x14086d5d0, 0x14117abb0: 21 rows -> 0).
**46.3 Constants with all bits set** (alternative `sign`, `rcalt.unsigned`). `GrgRewriteImmedAsReg` 10188c00 finds the register of a constant through a hash over
kind and both 4-byte halves; `Tuple::CmpLeafs` compares the same way. -1 of type int has the upper half set, 0xffffffff of an unsigned does not: two
constants, never one register, never one known value. In the bytes: a store that keeps 0xffffffff as an immediate beside a register with -1 (`or r,-1`, always there in
front of `lock xadd`), or `mov r,0xffff` beside `or r,-1`. Which one is unsigned the bytes do not say. `NColMdNoFoldBenefit` 100cb140 (when a constant goes back into its
instruction): only for constants of up to 4 bytes or in the range of a signed 4-byte value, never for a 2-byte operation; for speed each use then costs nothing (0),
except a zero moved into a register (1); for size a store costs its operand size - 1, imm8 operands 1, others the operand size. When all uses of a lifetime
can take the constant (no use answers 0x7fffffff) and it is defined by equal instructions, `NColFoldTooCheap` 10066040 folds it, so two stores of -1 stay immediates; one use that needs
the register (`xadd`, 2-byte store) keeps it for all.
Solved 0x140678db0, 0x141d72be0 (whole reader). Rare: 9 of 20,000 functions have both 4-byte forms, 33 have 0xffff beside -1.

## 47. Widths and float tests, read 2026-12-23 evening
**47.1 Float compares (`LoCmp` 101860b0, read in full).** Integers: `cmp`, a constant in first place goes to the right and the relation is
turned round. Float: `ucomis*` for == and !=, `comis*` for the order relations. Precise mode (bit 31 of the function's options and
`FPMOperationIsAllowed(3)` 1010ac10 false): `!=` gets a parity jump to its own target in front of the `jne`, `==` a parity jump to a new
label directly behind the branch; order relations go through `LoCorrectRelativeCCForNanCompare` 10186360: a branch that is turned round
(`if (C) S`) ends as `jb` / `jbe`, one that is not (`if (C) goto L`) as `ja` / `jae`, the operands exchanged to get there. Fast mode: no
parity jump, operands and relation as written, except that a constant or a memory operand in first place goes to the right (relation turned
round). Probes: nan1.cpp in both modes, par1.cpp.
**Inverse** (`rclow.Lift.unordered`): `ucomiss; jp X; jne X` and `ucomiss; jp F; je Y; F:` are one test for (in)equality. 27 of 25,000 functions
have such a test. Open: the form with a plain `mov` between the two jumps (`r = c ? a : b`).

**47.2 Sign of a 2-byte constant.** `mov r32, 0FFFFh` is the unsigned constant, `or r32,-1` / `mov r32, 0FFFF8000h` the signed one (probe
neg1.cpp; see 25.9). A 4-byte constant 8000h..FFFFh stored as 2 bytes is printed as `(u2)`, and the store gets the unsigned type.

**47.3 `SizeOpt` 10143160: which operations get narrower.** Per block: `SzoHiZero` 10143220 (forward: how many upper bits of a value are
known to be 0, or copies of the sign of its low 8 / 16 / 32 bits) and `SzoHiGarbage` 10143a50 (backward: how many upper bits nobody needs)
are repeated until nothing changes, then `SzoShortenToWord` 10143870, `SzoWidenImmediates` 10144c30. Both know only values made and read inside the
block (temporaries of the block).
- **Compares** (`SzoResizeCmp` 10142bc0, for the compare of every branch and QUESTION). To 1 byte when both sides have at most 8 bits that can
  be set and the relation is ==, != or unsigned; or, for any relation, when both sides have at most 7 bits or are extensions of a signed
  byte. To 2 bytes with the same rule for 16 / 15 bits, but only when the first side comes from a value of 2 bytes.
  An 8-byte compare never becomes a 4-byte one.
  "Unsigned" = `SzoUnsignedCC` 101aa370: a relation that is its own entry in the table of unsigned versions at 100025fc; that holds for
  the four unsigned relations and for == and !=.
- **Operations** (`SmdResizeWorthIt` 10142330). 4 bytes to 1: an `and` only when its one reader is a compare with 0, or with a single
  bit that is not its mask; a move of a constant; a load only under a condition on its alignment; add, or, xor, shifts: never.
  2 bytes to 1: always. 8 bytes to 1: always; to 4: add, sub, mul, and, or, xor, moves with a memory operand on the right.
  Nothing gets narrower than its reader reads (except the count of a shift).
- So `and edx,1Fh; cmp dl,9` is an int compare, `(v & 31) > 9`, that the compiler cut down. A compare written in bytes, `(u1)(v & 31) > 9`,
  gives `and dl,1Fh`: the front end moves the conversion inside the `and`.
- **Inverse** (`rclow.Lift.squeezed`, option `sqz`): a byte compare of a value made with 4 or 8 bytes in the same block, whose known upper
  bits satisfy the rule, is printed with the width of the value. 126 of 8,400 functions had the byte form where the game keeps
  4 bytes; the ten looked at first: nine exact at the first text, one no case of the rule (the value lives in several blocks).

**47.4 Functions without a text (1.2 % of all, 12 % from 900 bytes on).** Not compiler decisions but limits of the reader, removed:
- the old reader (`rcdec`), which the lifter asks for signatures and calls only, gave up on values it could not type: with option `join` such a value
  is unknown instead (`Dec.refuse`, `rcsem.LAX`);
- a frame cell that is set in parts and read whole (a struct built in place and copied) stays one object in the frame layout
  (`Lift.odds`, `rcframe.Cell.mix`);
- the address behind the last element of a frame array, where a saved register or the return address lies, belongs to the array
  (`Lift.atobj`);
- `mov rax, rsp` of the prologue still in rax at a `ret`: nothing is returned (`Dec._entry_rax`, `_rax_written`);
- a whole vector in xmm0 at every `ret`, written behind the last call: the result is a vector (`Dec._vector_ret`).
- registers set for an access to thread-local storage (`mov ecx,[_tls_index]; mov rax,gs:[58h]; mov edx,off; mov rax,[rax+rcx*8]`) are no
  arguments of the next call (`Lift.tlsleft`, `tlsregs`), and the thread's block put away in the frame is not a variable: every cell or variable
  that only ever holds a part of such an address is replaced by the address (`Lift.steady`, the cell goes to `fn.wall`);
- single bits of a value loaded from memory keep the parts of the address (`Rows.leaf`);
- `cvtdq2ps` of a plain int inside vector code is the conversion of one int, `_mm_cvtepi32_ps` only when the source register holds a whole vector;
- `rdtsc; shl rdx,20h; or rax,rdx` is the value of `__rdtsc()`: 590 functions of the game, 320 of them from 900 bytes on (`simp`:
  `X | ((X >> 32) << 32)` = X).
Of the 134 functions of two random draws that had no text about 110 have one now; what is left is in the checkpoint file.

**47.5 What a float text does not show, and what it does** (probes dot1.cpp, gem1.cpp, both float modes; the routines are not read):
- A constant whose initializer is visible (`static const`, `extern const` with initializer, element of a const array) is the literal: the same
  `__real@` symbol, the same code.
- A VARIABLE as a factor is loaded into the register that takes the product (`movaps xmm1,xmm0; movss xmm0,[K]; mulss xmm0,xmm1`), a literal is a memory
  operand (`mulss xmm0,[K]`). In a difference or a quotient both are memory operands.
- `x / C` with a literal: `divss` in precise mode, a product with the reciprocal in fast mode, which is the code of `x * (1/C)` as well.
- A sum of three products: the grouping stays as written in both modes; the two products of the inner sum are put in one order by the
  compiler, so `(z + y) + x` and `x + (y + z)` are the same code. Named products or written out: the same.
- `float t = (float)(x * y)` with a double y: what shows is the conversion, named or not (`(float)(x * y) * x` is the same code, `(float)((x * y) * x)`
  is not).

## 48. Pointers through which nothing else is reached; the place for an object returned by value (read 2026-12-23)

**48.1 Who gets the property.** `WpaBottomUpLocalProcessFunc` 1010daf0 runs per function in front of the optimizer.  It takes the property away
from every pointer parameter (`SSSetIsWpaNoRestrict` 100ceb40) but those `WpaIsRestrictByDesignParam` 101976c0 accepts:
- the hidden pointer to the object returned by value: `WpaSymIsHiddenParam` 10197720 → `EntryHasReturnUDT` 10095c30 looks at the NAME
  `__$ReturnUdt` of the first two parameters (an ordinary parameter with that name is treated the same way);
- `this` of a constructor, only with the switch at TLS+0x123f4 on (managed code; never set for native code);
- a parameter with a recorded answer (`WpaCodeGenParamIsRestrict` 101016d0, whole program).
A pointer VARIABLE keeps it only while every definition is the constant 0 or the result of a restrict call (`WpaBUProcessDefinitions` 1010df20;
`WpaTupIsRestrictCall` 10103640: callee declared `__declspec(restrict)`, i.e. malloc, not operator new).  `__restrict` on the variable
(`WpaSymIsUserRestrict` 1010dab0) needs neither.

**48.2 Which uses end it.** `WpaBUProcessUses` 1010dbb0: a use as an address (bit 0x80 of the operand's flags at +0x1c; machine code 1010dc51 .. 1010dc5f) or in a compare is harmless, also through one added
offset with a single reader (`WpaBUTupUsedInRestrictSafeContextOnly` 1010e6a0: 0x52c / 0x52d, end in an address or a compare); a volatile operand (bit 0x100) ends it at once; being an argument
ends it unless the callee's parameter is known as unaliased (`WpaBUOpargIsRestrict` 100cf640), being stored ends it, being returned ends it for all but the design
parameters (case 0x528).  Probe `slotp.cpp`: used as an address and returned: kept; argument, argument + 8, stored: lost; compared with a
value from memory: kept; with `__restrict` written, being an argument does not matter.

**48.3 The alias index of a named pointer** (`GetDerefIndex` 100d3340, read to the end 2026-12-24). Every pointer variable that is read through gets an index; two accesses with different indexes may
hit each other, so a store through one ends what is known through the other. In this order: (1) the definitions that reach the access are the ones of an earlier access through the same variable
(`ItfSameValue` 100d3790: equal sets, also in another block when the live-in / live-out sets agree): the same index; (2) several definitions reach, or the variable is `__restrict`, or it still has the property
of 48.1: a new index; (3) its one definition is a plain copy (0x510) of another tracked pointer VARIABLE (`GetCopy` 10196810: source is a symbol with bit 3 of +9): the index of that variable; (4) every other definition
(an addition, also of 0; a value loaded from memory; a call): a new index. Above 0x17b8 indexes: index 1, which meets everything.
So `q = a;` changes nothing, `q = &a->first;` and `q = a->p;` do: a value known at a place is loaded again behind a store through the other pointer.

**48.3 What it changes.** `ComputeSymPointsAtSets` 100708f0 gives such a pointer an object of its own, so in the first copy pass and in the scheduler accesses through
it pass every other access.  `MscRVOProcessFunc` 10095540 replaces the one local object that is copy-constructed into the hidden pointer by the
pointer itself, so `return R(..)`, a named object, class or plain struct all give one code.  A struct assignment into such a place writes its last two parts in the other order
than single field copies do.

**48.4 Inverse.** Bytes show only that the pointer comes back.  Option `slot` of the lifter (default on for the SECOND parameter, a member function that returns an
object; `Lift.slotof`, `kept_safe` = 48.2): `alias` answers no for the pointer against anything else, the parameter is printed as `PR` (`typedef P_* __restrict PR`), which
gives the same code as the by-value form.  `return this` looks the same for the first parameter: only an axis (`slot=01`).  Of 8,000 functions 231 texts change with it: 110 exact against 132 with the plain parameter, so it is no default.  72 of 5,000 functions hand back their second
parameter.  Measured on 8,000 functions: 9 exact only with it, none lost; without the condition 48.2 two were lost (0x142078150, 0x14221f3d0).
Alternative `free` (rcalt.unaliased): any pointer the text reaches memory through as an unaliased one, or back; on 146 functions the
reader had missed it alone solved 2 and brought 3 nearer.  rcmem knows the type (`R<name>` = an object of its own).

## 49. A way out that was folded away shows in the frame; a dead read of a whole struct (2026-12-23)

**49.1 The mark.** `MdmFlagUnsafeForStackPackParams` 10072750 (29.1) runs in the first setup phase and tests the bit vector +0x9c of the entry record ("block lies on every
way"). A condition that an expanded helper turns into a constant (`static bool f() { return false; } .. if (f()) return;`) is still a branch then, so no block behind it lies on every way and no
parameter is taken off the list: a local of at most 8 bytes goes behind the homes of ALL parameters although a parameter with a free home is read plainly on every way. The
branch itself is folded later and leaves nothing else. Probe forms: `if (hf()) return;` in front of everything, helper returning the constant false.

**49.2 Inverse.** Option / axis `fold0` (`Lift.vanished`, text function `wayout`): default when the contradiction is found, "0" off. The cell must be free: neither an object nor a
variable whose address is taken, and not a cell the register saves pass over (`MdmUsesOneParamHomeLocation` 1008fc00: something that is stored and never read lies there, 29.14 d). That last condition
came from reading `ColorStackElements`; without it 8 of 27 functions got worse.
8,000 functions: 18 texts change, exact 3 with / 2 without, fewer rows 13, more 1. A template family of the scripting layer (0x142107c80, 0x14228cc20, 0x1422cade0, 0x141361160) is exact in the whole reader with it.

**49.3 Dead struct read.** `mov rax,[rax]` whose value nobody reads, into the pointer's own register: a whole struct with volatile content read and thrown away (`(void)*(volatile T*)p`). A scalar volatile read takes another
register (probes `dead1.cpp`, `dead2.cpp`; the pointer still lives at the read of a scalar, the struct read is one tuple that ends it). 58 dead loads in 30,000 functions, 8 of this form: noted, not written.

**49.4 Values nobody reads at all**: 389 of 19,499 functions (2.0 %) hold a register definition without a reader: a load written again 115, a register copy at the end of a block 78, a copy written again 53, a constant 16. No rule.

**49.5 Eight-byte arguments.** `LoLoadArgIntoReg` 10147ae0 moves an argument into as much of its register as the argument has bytes. So an 8-byte `mov` into an argument register proves an 8-byte parameter, whatever type was stored in
the place before (a union handed over by value). Option `arg8` (`Lift.moved8`), for callees without a known type only.


*Sections 50 to 54 are the notes of five agents (2026-12-23), in their own words, one per group of source forms the reader could not produce. "Read" in them means the agent
read the routine. Checked by me in the compiler's code as well: `LoCheckCallRetToJmp` 1016cfe0, `LoLoadArgIntoReg` 10147ae0, `CgiMemcmpUnroll` 1014f260, `GoptSingleUseCopyProp` 1010c770 (definitions and
uses are counted at symbol + 0xc, the base symbol), `GoptSingleUseCpropDef` 101a7ba0, `MscQuestionToAbs` 1018ed30 (not for == and !=, one arm a negation, compare against zero), `LoCorrectRelativeCCForNanCompare` 10186360.
They correct earlier sections: 28.7 (`mov eax,1` does not prove a 4-byte variable: `E ? 1 : 0` into a byte variable gives it too), 30.3 (a value is read again in front of the operation inside an arm as well),
39.1 (an object pointer can stand where its base gets its value). `movzx r32,m8; test r32,r32` is a variable with a second reader, not a volatile field.*


## 50. Width and sign of integer variables, conversions, constants in variables (agent typ; merged into rc (8e66c6c))
Merged into `rc/` on 2026-12-23 (the copy this was written in is not kept; listing of a probe: `pr FILE`).
All rules in own words; a rule without a routine is marked "not verified in the code".

### 50.1. What the compiler does with widths (read in the code)

**SizeOpt 10143160.** Clears the per-symbol width facts, then for each block `SizeOptBlock` 101431d0: a forward pass
(`SzoHiZero` 10143220) and a backward pass (`SzoHiGarbage` 10143a50) take turns until neither changes anything (50 rounds at
most), then `SzoShortenToWord` 10143870, then `SzoWidenImmediates` 10144c30 (one `SmdWidenImmediate` 10146a90 per instruction).

* Forward facts exist only for values with ONE known definition (temporaries). `SzoInstrHiZero` 10143670 knows how many upper bits are zero for:
  a conversion, AND (the larger count of both sides), OR (the smaller), an unsigned right shift by a constant. Everything else
  counts as 0. A second fact, "the upper part is the sign extension of the low 32 / 16 / 8 bits", comes from 10143620 / 101437d0 / 10143820.
  **A variable with two definitions, or one that is read twice and therefore kept, has no facts: its compares stay 4 bytes wide.**
* `SzoResizeCmp` 10142bc0 tries the sizes 1, 2, 4 for a compare: (A) both sides have at most 8w significant bits and the relation is
  unsigned or an equality (`SzoUnsignedCC` 101aa370); (B) both sides have fewer than 8w bits, or are sign extensions of the low part: any relation.
* `SmdResizeWorthIt` 10142330 decides whether the narrower form is taken: a register result whose first reader takes more bytes is
  not narrowed (a shift count does not count as such a reader); 2 -> 1 always; a 4-byte compare -> 1 yes, -> 2 only when its left side is
  a conversion from 2 bytes or a 2-byte move; a 4-byte AND -> 1 only when its reader is a compare with 0, or with a positive power of
  two that is not the mask itself; a constant move -> 1 when the constant is not 0; other 4-byte operations never -> 1; 8 -> 1 yes; 8 -> 4 / 2 only for
  move / add / sub / mul / and / or / xor with a memory operand; an 8-byte compare never -> 4.
* Backward: operations are narrowed to what is read (`SzoInstrChangeable` 10144020, `SzoLeafChangeable` 10144250), masks and conversions whose
  effect nobody reads are dropped (`SmdRemoveHiGarbage` 10144470).
* `SmdWidenImmediate` 10146a90: a 2-byte constant is loaded into a 4-byte register, unless it is a shift count or fits a signed byte as it is
  stored. The value is widened as it is stored: 65535 of an unsigned operand gives `mov r32, 0xffff`, -1 of a signed one `or r32, -1`.

### 50.2. New defaults of the lifter (the bytes decide)

#### 50.2.1 `szo`: a narrow compare whose left side was made in 4 or 8 bytes
`and eax, 31; cmp al, 9; jle` : the AND is a 4-byte operation, the compare has 1 byte. Only `SzoResizeCmp` leaves this pair: a source operation in 1 byte
gives `movzx eax, [m]; and al, 31`. So the compare is written in the width of the operation: `(x & 31) > 9` with an int x. Condition: the left side is a
conversion of a 4- or 8-byte AND / OR / SHR whose upper part is known clear (`bitsof` in rcszo = the facts of SzoInstrHiZero, also through a variable with one definition), and the constant fits
the bits of case (A) or (B). Second case: a 1-byte AND of a 4-byte load whose result is compared with a power of two that is not the mask: AND and
compare in 4 bytes (`SmdResizeWorthIt`, probe p1 `==8`).
Probe p1.cpp: signed `jle`, unsigned `jbe`, `==9`, `==10 with mask 143`, `==8`, the 1-byte forms, the 8-byte forms.
Rows: 0x14215e280, 0x140bca390, 0x1420e68e0, 0x140b1adb0, 0x14215e9a0, 0x14182f150 2 -> 0 each.

#### 50.2.2 `word`: a 2-byte compare with a constant in a register is unsigned
`mov ecx, 0xffff.. ; cmp [m], cx`: SmdWidenImmediate loads the constant into 4 bytes as it is stored; bit 15 set and the upper half clear = the compare is of an unsigned
short, also for == and !=. (Was only used for arithmetic, function `inreg`.) 0x142489a60 2 -> 0, 0x1424b3150 the form is right, the register is not.

#### 50.2.3 `argb`: an argument of 1 or 2 bytes
`movzx edx, bl` in front of a call where bl is a byte value that was already clean (`movzx`, a byte operation) = the PARAMETER of the callee has 1 byte; a callee with a 4-byte parameter
gets `mov edx, ebx`. Two equal byte constants side by side (`g(a, 1, 1)`) give `mov r8b, 1; movzx edx, r8b`. Probe p2.cpp (byte variable kept over a call, u1 / u2 / u4 parameter; masked call result; direct loads and direct results: the same
bytes for both, no rule).  Rows: 0x140daf9c0 -> 0, 0x140466660 1 -> 0, 0x1429703a0 2 -> 0, 0x1404b9750 4 -> 0, 0x140f6ed70 1 -> 0.
The place of the movzx decides between the two readings (0x141f451c0, both texts compiled): the arguments are moved from the last one to the first, so with a 2-byte parameter `xor r8d, r8d` (third argument) stands in front of `movzx edx, bx`; a conversion written in the argument
(`(u4)a2`) is computed before the moves: `movzx edx, bx; xor r8d, r8d`. A movzx in front of the constant of a later argument stays a conversion.
Routine: `LoLoadArgIntoReg` 10147ae0 (read): the argument goes into the part of its register that is as wide as the argument itself (`RegGetSubReg` with 8 * size), with a move of that width.
A 1-byte register move is written `movzx r32, r8` later; which peephole does that is **not verified in the code** (probe only).

#### 50.2.4 `bsign`: the sign of a byte variable comes from its readers that extend it
A copy `movzx r32, r8` of a byte variable is how a register of 1 byte is copied and says nothing about its sign; `movsx` at a reader does. The class of the copy's movzx is no longer carried to the readers. 0x140da3d60: movsx right (2 rows left are another form).

#### 50.2.5 `cmov1`: a byte variable that a conditional move writes
There is no 1-byte cmov (rc_passes 28.5): `movzx ecx, bl; ..; cmove ecx, r14d; movzx eax, cl` = `u1 v = w; if (..) v = 1; return v;`. The move writes 4 bytes, but its source is a constant or a value of 1 byte and only the low byte is read:
the variable has 1 byte (the missing 1-byte cmov is taken from rc_passes 28.5, not read again). At least one definition must be a `movzx` copy of the narrow width (a constant alone in a 4-byte register would be made in the byte register: `xor al, al`). 0x140da46c0 4 -> 0, 0x140621c80 6 -> 1.

#### 50.2.6 `cshare`: a register that holds the constant already does not widen the variable
`mov ecx, 0xffff; cmp rax, rcx; cmovbe cx, ax`: the compare reads 8 bytes of the register, but every definition that reaches it is the constant (`GrgRewriteImmedAsReg` 10188c00, read: a constant is looked up by its two 4-byte halves alone, whatever the width of the use; the one register it gets
takes the widest size that is needed). The reader is the constant itself, the variable keeps the 2 bytes of its other readers.
0x1400c1310: the variable of the first minimum is now u2 as in the true source.

#### 50.2.7 `uword`: 65535 or -1 stored in 2 bytes
`mov eax, 0xffff; mov word ptr [m], ax` = the source stores 65535 into an unsigned short; `or eax, -1; mov word ptr [m], ax` = -1 into a short (SmdWidenImmediate). 0x140309420 1 -> 0, 0x1417225a0 7 -> 6, 0x141d72be0 9 -> 7.

#### 50.2.8 `ret1`: a result of 1 byte
On some way the last write to rax in front of the `ret` is a write to al alone (`mov al, 1`, `xor al, al`, `and al, 1`): the result type has 1 byte (`LoReturn` 1018d940, read: the value is moved into the part of rax that has the size of the return operation). 0x1401cfa70 5 -> 2 (the rest is `repz ret`).

#### 50.2.9 `imm16`: a 2-byte compare with the constant in the instruction
`cmp dx, 0xffff`, `cmp word ptr [rcx], 0x165`: SmdWidenImmediate 10146a90 loads a constant of a 2-byte compare into a register when it does not fit a signed byte. One that stands in the instruction was the constant of a
4-byte compare: `(x & 65535) == K`, made narrow afterwards by `SzoResizeCmp` 10142bc0 (4 -> 2 only when the left side is a conversion from 2 bytes or a 2-byte move, SmdResizeWorthIt). 0x14230af70 7 -> 0, 0x141b014dc 7 -> 5 (other cause left).

#### 50.2.10 `twob`: a 4-byte compare that SizeOpt left alone
`movzx eax, byte ptr [m]; test eax, eax` and `and eax, 3; cmp eax, 1`: the value has at most 8 bits, so SzoResizeCmp would have made `cmp byte ptr [m], 0` / `cmp al, 1` of it. It knows the clear upper part only of a TEMPORARY:
`SzoLeafHiZero` 10142fc0 (read) returns the noted zero bytes only when the symbol is the kind that lives in one block (field +18 of its record), 0 for a variable of the source. A variable with ONE reader is copied into the reader
(GoptSingleUseCopyProp 1010c770), so it had a second reader, which went after SizeOpt: `v == 0 || v == 1` that became `v <= 1`, `if (v) {.. if (v) ..}`, `v ? v : v`. Written as `v = ..; v = v ? v : v; if (v <= 1)` (the form of option hold).
Probes p8.cpp, p9.cpp (30 forms: expression, bit field, switch, two tests, signed / unsigned): the variable read twice gives the 4-byte compare, every expression the narrow one; `switch (x & 3)` keeps 4 bytes as well.
0x140d74d70 1 -> 0, 0x14209a120 4 -> 1, 0x1422a3f80 18 -> 16.
Not used yet: the opposite, a NARROW compare of a register with several readers = the expression was written out at each reader (a temporary of the optimizer), not kept in a variable (`run/szocen.py` counts them).

#### 50.2.11 `mixw`: a variable read in 4 and in 8 bytes whose definitions differ in width
A web with `movsxd r64, r32` definitions AND 4-byte definitions, every 8-byte reader reached by the extensions only: one signed 4-byte variable, the extension belongs to the 8-byte readers (`(s8)v`).
Decided by the place of the definitions; the merging of the two registers: **not verified in the code**. 0x1428f4db0 61 -> 19 rows, 31 -> 10 lines.

#### 50.2.12 `dem4`: an 8-byte difference that is only read in 4 bytes
`sub rax, rcx; sar rax, 2` with every reader taking eax: SizeOpt never narrows an 8-byte shift to 4 (`SmdResizeWorthIt` 10142330, read), so `n = (u4)((P - Q) >> 2)` and an 8-byte variable converted at each reader are the same bytes.
All definitions are 8-byte operations and at least two readers take 4 bytes: the variable gets 4 bytes, the conversion stands at the definition. No trace in the bytes by itself; it is the form of the true sources of 0x1402d7870, 0x1410c4330, 0x14111dea0, 0x1408b0690.

#### 50.2.13 `cmp8`: `cmp r64, imm` of a value that was made in 4 bytes
`lea ebx, [rax + 0x19]; cmp rbx, 0x20; jb`: a conversion at the compare (`(u8)v < 32ui64`, v of 4 bytes) comes out as `cmp ebx, 0x20` (probe p10.cpp: signed and unsigned, one compare and two), so the variable itself has 8 bytes. Only for a constant (in the
instruction or in a register that holds nothing else) or `test r64, r64`; against another register the conversion leaves `mov eax, ecx` and proves nothing. An equality compare is 4 bytes wide either way (SzoResizeCmp 10142bc0, case A) and shows nothing.
0x142975590 8 -> 0. The place where the compare drops the conversion: **not verified in the code** (OptPopLengthConvert 1004bbf0, read, handles add / sub / and / or / xor and shifts, not compares).

#### 50.2.14 Addition to 2.10
Counted over 3000 random functions (seed 77, `run/szocen.py`): 64 compares are read back by `szo`; only 2 of them have a variable with two readers on the left side (0x14218e6f0, 0x1423a4700). The opposite rule is rare.

### 50.3. New alternatives

#### 50.3.1 kind `type`: the type of ONE variable or parameter changed as a whole (rctype)
`retype(v, T)` changes the declaration (or the head line), every definition and every use together; a use keeps the type it was read with. A wide type puts the conversion at the definition, a narrow one at each reader.
Types offered (`kinds`, at most 3 per variable): every type a definition converts FROM and every type a reader converts TO; for a variable that only takes constants and truth values also 1 byte <-> 4 bytes. Nothing for pointers, objects, variables whose address is taken.
Why only these: SizeOpt and the conversion rules of the optimizer move a conversion between the definition and the readers or drop it; a type for which no conversion stands anywhere would have left one.
Sweep over 381 missed random functions (seed 501) with ALL types for all variables, 18976 texts, 42 did not compile: 5 exact by one change (0x1403ef2e0 u8 -> s4, 0x141048ea0 s4 -> u4, 0x1426d7e50 u4 -> s1, 0x1403827f0 parameter s4 -> s8, 0x141ec2f30 s8 -> s4). The many "improvements" of pointers to 4 or 1 byte are false: the address is cut, rows fall because code disappears.

#### 50.3.2 `own` for two types of the same width
`w = f(v)`, v dead afterwards: the same variable assigned again; v may be a PARAMETER ("the new value is written into the parameter"). It gave up when the lifter had guessed `P` for one and `s8` / `u8` for the other. Now one of them takes the other's type first.

#### 50.3.3 `choice` with a constant that stands in the variable already
`v = 1; ..; if (c) v = a;` also as `v = c ? a : 1` (the front end's nameless value; `cmovcc` into the register that has the 1): used by min / max written out.

Also in `type` (later additions): "type all v..": every 8-byte variable whose definitions only extend 4-byte values narrowed TOGETHER (a source writes its indexes one way); variables written `struct { T o; } v` (alternative local) are
retyped as well; a `P` variable that only extends 4-byte values counts as an index; 1- and 2-byte variables also get the 4-byte type; `sign` (-1 as 4294967295u) also turns the variable that receives the constant unsigned.

#### 50.3.4 `behind`: one store behind both ways
`if (c) { A *p = x; } else { B *p = y; }` came from `v = x / v = y; *p = v` (the block with the store is short and is copied to both ways) or from `*p = c ? x : y`. Three shapes are recognised: if / else, `if (c) { ..; return; } ..` with the
same end, and equal last statements behind the stores. `xor eax, eax; mov [m], al` alone is read as memset; beside `mov eax, 1; mov [m], al` it is the other half of `*m = c ? 1 : 0` (an int choice: 4-byte constants, probe p3 / p4).
"store behind": 0x141361160 3 -> 0 lines, 0x14128b670 8 -> 3 rows. "store of the choice": 0x1408208d0 2 -> 0, 0x1405d70c0 2 -> 0. The routine that copies the block: **not verified in the code**.

#### 50.3.5 `choice` "truth value given": a logical value handed to a 1-byte parameter
`if (E) v = 1; else v = 0; f(v)` -> `f((u1)(E))` with the parameter u1: `mov dl, 1` / `xor edx, edx` (the 1 is a byte, the 0 is not); a u1 variable gives `mov dl, 1 / xor dl, dl`, an int one `mov edx, 1`. Probes p3, p4. 0x140ea17a0 3 -> 2 (the rest is the place of a load).
The routine that makes the two constants: **not verified in the code** (front end value of && / ||).

### 50.4. Same bytes, no trace (checked with probes)

* unsigned `(n + 4 - 1) / 4 * 4` and `n + 3 & ~3` (p5.cpp, 4 and 8 bytes; signed ones differ).
* `f(4294967295u)` and `f(-1)` as an argument: `or edx, -1` both; stores of 4 bytes both; a RETURN of 4294967295u is `mov eax, -1`, of -1 `or eax, -1`; an 8-byte 4294967295 is `mov edx, -1` (p6.cpp).
* the guard of a loop as `0 < n`, `n > 0`, `i < n` with i = 0 (p6.cpp, signed and unsigned).
* direct loads and direct call results handed to a 1-byte or a 4-byte parameter (p2.cpp).

### 50.5. Measurements

* **Vocabulary** (`run/vocab.py`, 57 functions of the list that are not exact already, the state before the options imm16, twob, cmp8 and before 3.4 for memset / implied else, 3.5): lines left 1049 -> 961, functions at 0: 0 -> 3 (0x140ba70d0 2 -> 0, 0x141361160 3 -> 0,
  0x140da46c0 3 -> 0), 18 better, 1 worse (0x14086de60 62 -> 64). Large steps: 0x141758d20 16 -> 4, 0x1428f4db0 31 -> 10, 0x1409ff5b0 53 -> 37, 0x14184e9a0 28 -> 19. Files `runs/low/typ_voc0.jsonl`, `typ_voc1.jsonl`.
* **All defaults together** (13 options = 0 against the default, first text only, `run/optcmp.py`): see the table; seed 177 found one loss (0x141f451c0, option argb), which gave the order rule in 2.3.

  | 1000 random functions | texts that change | exact with / without | fewer / more rows | newly exact | lost |
  |---|---|---|---|---|---|
  | seed 77, 24-900 B | 25 | 6 / 2 | 17 / 2 | 0x14229e150 (12 -> 0), 0x1423a99a0, 0x1421c3580, 0x1422af520 (2 -> 0) | none |
  | seed 177, 24-300 B | 12 | 7 / 0 | 11 / 0 | 0x142240730, 0x1422405e0 (7 -> 0), 0x1418d2630, 0x1422408f0 (9 -> 0), 0x1416e67e0, 0x14215fa00, 0x14219a040 (2 -> 0) | none |

  More rows at seed 77: 0x141b355a0 26 against 16 (ret1: the result type is right, the result variable of 1 byte is missing; exact with the axis exit = one), 0x140d3e270 32 against 31 (cmov1).
* **Whole reader** (20 s per function, same limit before and after, machine busy with the other lanes). 28 functions of the list: rows 578 -> 545, exact 1 -> 3; newly exact 0x1400c1310 (4 -> 0), 0x14128b670 (5 -> 0); fewer rows 0x141758d20 14 -> 1, 0x1409ff5b0 5 -> 1,
  0x1412d9230 6 -> 4, 0x14188ab20 65 -> 52; two worse, 0x1408eaae0 30 -> 32 (871 bytes) and 0x141ea4320 179 -> 185 (890 bytes): their first texts have the same rows with and without the 13 options, so the difference arises in the search (2581 texts against 3055, 1279 against 1234; more alternatives or the load of the machine, not separated); the other 20 unchanged. Outside the list, functions on which a rule had been found (chosen, no random sample): 0x140ea17a0 1 -> 0, 0x1408208d0, 0x1405d70c0, 0x14230af70 2 -> 0. 0x14209a120, 0x142975590, 0x140d74d70 and 0x140da46c0
  were exact before as well, by an alternative or an axis; now the first text is right.
  The heavy run (`typ_a0`) was ended by me after 15 of 19 functions because it passed 4 minutes; the rest by `run/few.py` (one process). Not run on the other 36 functions of the list (3 of them are exact already, next line).
* 3 functions of the list (0x141435740, 0x141436e10, 0x14144c2c0) are exact by option `rb` alone: the stored results are older than that option.

### 50.6. Tried without success

* A type of 4 or 1 byte for a pointer: rows fall because the code disappears, the text is wrong. Pointers get no type.
* A shift by 24, a bit field, a volatile byte as the origin of `movzx eax, byte; test eax, eax` (p7.cpp): all three give other bytes.
* 0x141758d20, the last row (`lea eax, [r9 + r8]` against `[r8 + r9]`): operands of the sum swapped, declarations swapped: no change. 0x1409ff5b0, the last row: `mov rax, rbx` in front of the return, no alternative changes it (177 tried).
* 0x1408b0690, 0x1410c4330: the 4-byte difference is now the default (2.12), the rows do not move (11, 2): other forms are missing beside it. 0x1402d7870: the true type of the variable is offered (`type v6 u4`), the whole reader was not run on it.
* 0x140e92750 (`base + (s8)i * 8` against an induction variable), 0x1402f2df0 (four 4-byte zeros against two 8-byte ones), 0x1408c9cb0 (compare with a variable that holds a constant; copies `w = v`): no gain.
* 0x14067cda0, 0x141720750: the pattern of 3.5 is not recognised.

### 50.7. Open

* A result variable of 1 byte with a conditional move: `xor al, al; ..; movzx eax, al; cmovge eax, ecx` (0x141b355a0, first text only; the whole reader has it with exit = one).
* The result of an inlined function of type bool: `mov ecx, 1; movzx eax, cl` (0x141720750).
* A frame cell of 2 bytes stored with one immediate = two fields of 1 byte (0x140a93040, 0x140ebc080).
* Copies `w = v` of a parameter that an inlined helper takes by value (0x1408c9cb0, 0x1412d9230, 0x140c31f90, 0x142107c80, 0x1424d4880).
* One variable for several webs together with a type (kinds `apart` / `own` + `type` as ONE change): 0x1401ac2d0.
* A narrow compare of a register with several readers = the expression written out at each reader (2 of 3000 functions, 2.14).
* Not read: GoptSingleUseCopyProp 1010c770, PpEliminateMoves, the peephole that writes a 1-byte move as movzx, the block copying behind 3.4, where a compare drops the conversion of an operand (2.13), the front end's value of && / ||.

### 50.8. Statements that were wrong or incomplete

* BRIEF: the lifter's options are `self.opts`, not `self.opt`.
* voc1 / far2 are older than option `rb` (3 functions of this list are exact by now).
* rc_passes 28.7 "`mov eax, 1` proves a variable of 4 bytes": it also comes from `E ? 1 : 0` stored in a byte variable and from an inlined function of type bool.
* The lifter took `movzx r32, m8; test r32, r32` for a volatile field: a volatile read gives `test r8, r8`; the form is a variable with a second reader (2.10).
* The class of a byte copy's movzx was carried to the readers and hid a signed byte (2.4).
* The task: `((n + 4 - 1) / 4) * 4` leaves no trace against `n + 3 & ~3` for unsigned n; the vocabulary counts such a pair and `0 < n` against `n > 0` as differences, the bytes are the same.
* The form "tags" (`mov r8b, 1; movzx edx, r8b`) also comes from two equal byte constants side by side.

### 50.9. Files

Changed: `rclow`, `rcread`, `rcalt`, `run/optcmp.py` (prints "more rows by default" too). New: `rcszo`, `rctype`, scripts `run/` (pr = listing of a probe, exeasm = listing of a function, rr = rows of the first text, apf = every alternative on a stored text,
sbt = replacements in a stored text, fd, few = whole reader in one process, smoke, szocen, typcen, sweep, snap). `rc0 run0 rc1 run1 rc2 run2 run/few0.py` are frozen states for the measurements and can be deleted.


## 51. Conditions, joins, merged tails, loops (agent flo; merged into rc (8e66c6c))
Merged into `rc/` on 2026-12-23. Changed: rclow (six lifter rules), rcalt (share, call of the
new module), rcread (LATENT), new rcways (alternatives), run/subl.py (string.h for memcmp).
Every option: "0" = off. "Exact with / without" = first text of the lifter, no search.

### 51.1. What the late flow routines do (read; which source forms end as the same blocks)

- **FgTryTailMerge 100b6d60** (at `jmp L`, not in PGO mode 1). The stretch in front of the jump and the stretch that falls into
  L both get a dependence graph; from the end upwards ready nodes that match are paired in ANY order the dependencies allow.
  One matching instruction is enough, there is no size limit. The jump then goes to a new label in front of the merged part and
  its copy disappears. Helpers read: FgDagFindStartTuple 100b8c60 (a stretch goes back at most 30 tuples; ends at pragma-like
  tuples, a switch, a jump with flag 8; with the speed flag it may begin AT a conditional branch, not go past it),
  FgMdInstrsMatch 100b53a0 (same op, equivalent operand lists, same type bits; calls also compare one word more; jumps: same
  condition and the same or neighbouring labels; labels never).
  Forms with one result: `if (c) { A; X; } else { B; X; }`, `if (c) A; else B; X;`, `.. { A; goto L; } B; L: X;`. So a
  statement at the end of both arms and the same statement behind the if are one thing: alternatives `fork` / existing `join`.
- **FgTryCommonTailMerge 100b4d10 / FgDoCommonTailMerge 100b4e10**: all pairs of UNCONDITIONAL jumps to one label, repeated while
  something merges. Compares backwards in STRICT order (no dependence graph). With the speed flag merged only when one of the copies
  is a WHOLE block (FgTailMergeWithoutCheck 10197990: an unconditional jump or return stands in front of the common part, or a
  conditional branch round the jump) or the common part is larger than 20 bytes; for size more than 2 bytes. Three out-of-line
  pieces (1029cafe, 1029cb16, 1029cbbe) not read.
- **FgTryCommonHeadMerge 100b2a00 / FgDoCommonHeadMerge 10177ff0**: despite the name also a merge of equal code in FRONT of jumps to one
  label, for labels nothing falls into. Strict order, ONE instruction is enough, no size and no speed condition; user labels (goto of the
  source) prevent it. The common part moves in front of the label. So equal last statements of arms that all jump to a label nobody
  falls into always end as one copy: writing them once or in each arm is free, the bytes do not decide.
- **FgTryLoopInversion 100b48c0**: only when the speed flag is OFF. No meaning for /O2 functions. Dropped.
- **FgJumpInvert 10048620, FgFixInvertedBranches 100b4140**: `jcc A; jmp B; A:` becomes `jncc B; A:`; early and late version. So `if (c) goto A; goto B; A:`
  = `if (!c) goto B;`: only the condition's turn is free, nothing to add.
- **FgAdjustJumpToExitGoto 100b3fc0**: a jump to a label that leads directly to an exit becomes a copy of the exit tuple. Says nothing about the source.
- **FgCodeMotion 10048d90** (with FgCanMoveCode 10049530, FgSafeLocation 10049620): (1) `jmp L` where nothing falls into L and L lies behind
  the jump: the code between goes behind L's stretch, the jump disappears; (2) a plain jump whose target stretch (up to its own jump) is at most
  20 bytes with the speed flag (2 for size) gets a COPY of it; (3) stretches that end in a call that never returns move to the end of the function.
  (2) is what doubles small epilogues: `movzx eax, sil; mov rsi, ..; add rsp; ret` twice = one `return v`.
- **FgRemoveRedundantJcc 101c2520**: from a conditional jump on over removable labels and instructions that leave the flags alone to the next jump. Same target right behind: the
  conditional jump goes. An exit right behind: it becomes a plain jump. A conditional jump on the SAME flags: gone when the first one's fall-through makes its outcome certain (table of condition codes that follow from
  each other), or a plain jump when it is the inverse. So two source tests of one comparison (`if (a > b) .. if (a <= b) ..`) can end as one; the bytes do not show it.
- **FgRemoveChainCondUncondBranches 100b34b0**: a conditional jump directly followed by a plain jump to the same label goes, its compare stays: that is the origin of a compare or `dec reg` nobody
  reads (`dec eax; je L; jmp L`, 0x1424d4880).
- **FgCoalesceLabels 100b2c30**: labels in a row become one, a user label is the one that stays. **FgTryEpilogMerge 101c27c0**: for a label whose stretch ends at an exit (label
  used fewer than 101 times) all merges of above are tried again. **FgCheckConditionalInversion 10186020**: which single instructions have an inverse (setcc, cmovcc). None has a source form of its own.
- FgFixJccToJcc / FgCompareMerge: rc_passes 20.2.

#### Tests with a known outcome (read for rules `two`, `zero2`, `cyc`)

- **GoptConstantFoldCompareBlk 101119f0** (also called without copy propagation by GoptQuickConstantFoldCompare 101119c0): for block B with a
  conditional branch it follows each way out over at most 10 plain jumps and at most ONE assignment to the first real tuple. When that is a
  compare whose branch follows without side effects, the way is led past it if the outcome is known. Known means: (a) after copy propagation both sides
  are constants, or (b) B's own compare has the SAME two operands (also exchanged) and the condition code is the same or the exact inverse.
  Nothing else is concluded: `n != 0` says nothing about `0 < n` (unsigned), and for < > also the signedness must agree.
  Further conditions: the second compare lies LATER in block order than B; it is not in a loop that B is not in.
- **GdfInsertAssertions 100c0280 / GdfInsertAssertion 100bf0f0**: behind a compare + branch both ways get the fact as an "assertion" tuple (one opcode per
  condition code: ==, !=, and the four relations; HshGetAssertionOpcode 10164f90). NO assertion when an operand is a temporary with a known definition
  (a loaded value or a computed one that is not a variable). An assertion on `[p+m]` belongs to that operand, HshEnterAssertion 100a2cf0 hangs it on the
  kill list of its symbol. HshCompareAssertion 10164f30 looks up exactly the opcode of the later compare: again no implication between codes.
  Also a `!= 0` assertion for an address that was used to load or store.
- So a second test that STAYED in the machine code proves that the two tests ask different things: other operand (memory against
  variable), other code (`!= 0` against unsigned `0 <`), or something in between that kills the fact. The reader's default `vain` knew the first
  kind (new variable) and the third; the forms below were missing.

### 51.2. Lifter rules (defaults: the bytes decide)

#### 51.2.1 `zero2`: `if (n) { for (i = 0; i < n; i++) ..`
Routine: GoptConstantFoldCompareBlk 101119f0 (b), read. Condition: a second test `v != 0` / `v == 0` of a register whose outcome is known, whose
"go on" way leads (over blocks with effect-free assignments only) into the head of a counting loop that ends with an UNSIGNED `i < X`, X = the same variable or the
same memory. Form: the second test is written `0 < n` with the unsigned type (method `loopguard`). FgJumpInvert / the machine
lowering turn `ja` against 0 into `jne` later (seen in the bytes; the place of that change not read).
Probe: 0x140895ba0, four hand forms (inner `while (i < n)` under the outer if; `0 < n`; `i < n`; the outer if with u4): all 0 rows; `n != 0` twice: 10 rows.
Numbers (functions with a second test, 70,000 of 24-900 B looked at by disassembly, seed 77: 164 have one; sample 100 without a call in between + 58 with):
100: changed 37, exact 23 with / 0 without, fewer 34, more 3 (each by 1-2 rows), lost 0. 58: changed 2, fewer 1, more 0.
Fresh sample not looked at before (70,000 more, seed 78: 154 with a second test, 90 new): changed 28, exact 19 / 0, fewer 27, more 0, lost 0.

#### 51.2.2 `two`: `if (p->m) { w = p->m; ..call / lock.. if (w) ..`
Routines: GdfInsertAssertion 100bf0f0, HshEnterAssertion 100a2cf0 (read): the fact belongs to the operand `[p+m]`, not to w. That both loads become one (the load merge of
GlobalOptimize) is seen in the bytes, not verified in the code. Condition: the definition of v is a memory load directly in front of the first test `v cmp const`, it is the only
definition that reaches the second test, v is live in exactly one arm of the first test and that arm is entered only from there. A call inside the address is kept in front in a new
variable. `vain=two` forces it.
Probe: 0x14203d640 (3 hand forms), 0x140db4840 (2 hand forms): all 0 rows, before 2.
Numbers: 58 functions with a call / lock between the tests: changed 33, exact 15 with / 0 without, fewer 24, more 7, lost 0. 100 others: changed 13, exact 4 / 0, fewer 9, more 2, lost 0.
Fresh sample (seed 78, 90; one of them, 0x14203d640, is the function the rule was written from): changed 28, exact 9 / 0, fewer 23, more 2 (0x140f6d800, 0x140f21050), lost 0.
The "more" group: 0x140f213a0, 0x140f20f60, 0x140f21130 (4 -> 15, 15 -> 17, 16 -> 21: right structure, registers differ), 0x141cf5830 (3 -> 10, registers; with the counter's result tested directly instead of through v2 it is 0), 0x142972f90, 0x140766a10, 0x140619e70.

#### 51.2.3 `cyc`: no way from behind a test may lead back to it
Routine: GoptConstantFoldCompareBlk 101119f0, read: a way is only led past a compare that lies LATER than the branch that knows the outcome. The reader's `unthread` (inverse of that folding)
also took ways that come from behind the test, so it made a `do {..} while` nobody wrote. Condition: p (the block whose way is led back) must not be reachable from q (the test).
Probe: 0x141c6d360 (member-wise compare, two pointers: `if (a && !b || !a && b) return false; if (a && b && !a->IsEqual(b)) return false;`) 15 -> 0 with the form of the source.
Numbers (100 functions with a second test, seed 77): changed 9, exact 2 / 0, fewer 9 (all of this family), more 0. 90 fresh ones (seed 78): changed 8, exact 3 / 0, fewer 8, more 0, lost 0.

#### 51.2.4 `below`: `if (v <= 0u) X;  if (v) ..` for a value out of an inlined function
Routine: GoptConstantFoldCompareBlk 101119f0 (a), read: behind `if (v == 0) X` v is the constant 0, a following `if (v != 0)` would be led past there. When the bytes still show the second test, the value went
through an inlined function that tested and returned its OWN variable: two assignments stand in front of the test, the routine looks over one. Condition: a test `v ==/!= 0` (4 or 8 bytes, integer) whose outcome is
known from an equality `v == 0` of the only way in. Form: the first test as `v <= 0` unsigned (same code `test; jne`, and no equality is known); a real inline function gives the same bytes but the reader cannot write one.
Probe: 0x142126450 (`c = next(p)` with `if (c == 0) --p;` inside): inlined helper 0 rows, `(u4)v <= 0u` 0, `!((u4)v > 0u)` 0, one copy 6, two copies written in the caller 6 (collapsed before), `v < 1u` 4.
Numbers: 100 functions with a second test (seed 77): changed 3, exact 1 / 0, fewer 3, more 0; 58 with a call in between: 0; 90 fresh ones (seed 78): 0. Rare.

#### 51.2.5 `cont`: the test at the end of a loop behind an if
Same routine, read. `do { ..  if (!c) X;  } while (c);` ends in the bytes as `test; jne head; X; test; jne head`: the way with c != 0 was led past the last test. `unthread` left the last test of a loop out, so the
reader wrote a goto into the loop. Condition (method `goon`): both tests compare the same operands, one way leads from the first to the last, nothing sets the variable in between.
Numbers: 100 (seed 77): changed 2, exact 1 / 0 (0x142126450, together with `below`), fewer 1, more 0; 90 fresh: 0. Rare.

#### 51.2.6 `mcmp`: `memcmp(&a, &b, n) == 0`
Routine: CgiMemcmp 1014edc0, CgiBestMemcmpExpansionMethod 1014ee70, CgiMemcmpUnroll 1014f260 (read): a constant length whose result only feeds a jump or a compare with 0 and that needs fewer than 4 pieces is
unrolled: pieces of 8 / 4 / 2 / 1 bytes, the LEFT side is loaded, `cmp reg, [right]`. A plain `a == b` of two memory operands loads the RIGHT side. Condition: ==/!= of two plain memory operands
of the same size 1 / 2 / 4 / 8 (not float) where the machine loads the left one. Not read: CgiMemcmpLoop 1014f900, CgiMemcmpLoopUnroll2 1024ce70, RdrConstMemcmpIntrinsic 101a9ad0.
Probe: probes/memcmp.cpp, n = 1..9, 12, 16 (`== 0`): 3 = 2+1, 5 = 4+1, 6 = 4+2, 7 = 4+2+1, 9 = 8+1, 12 = 8+4, 16 = 8+8, left loaded each time; `==` loads the right side.
Numbers: 0x141b84d70 2 -> 0. 1,491 random functions (seed 77): left loaded in 2, right in 69. 100 of 213 functions picked by disassembly (40,000 looked at): changed 3, exact 0 / 0, fewer 3, more 0, lost 0. Rare.
A memcmp of 3, 5, 6 .. bytes comes out as several joined by &&: merging them is not written (same bytes).

### 51.3. Alternatives (the bytes do not decide)

- **retw** (rcways.retwidth): `u4 f() { return (u4)v; }` against `u1 f() { return v; }` and back, from any text the search stands on. Before, the width was only
  the lifter's axis `rb`, so a search that started on the better scored u4 text could never come to the u1 text (it lost there by 15 rows before the loop flag was found).
  Routine: the front end widens the value at the return, FgCodeMotion 10048d90 copies the epilogue only up to 20 bytes (read): with u4 the `movzx` stays with the use.
  Probe / numbers: 0x1412d9230 6 -> 0, 0x140c31f90 6 -> 0; on the 27 other stored best texts where it applies 0 better (0 errors).
- **result into V** (rcways.into): the variable one return hands over takes the other returned values too, one return at the end. 0x140226a40 3 -> 0.
- **share return** (rcalt.canshare / alike): two returns are "the same" also when they differ only in casts, and a return equals what follows the enclosing blocks.
  Inverse of FgTryTailMerge (read) / FgEarlyTailDup (not read by me) for returns. 0x140dbc9a0 2 -> 0.
- **fork** (rcways.fork): statements behind an if at the end of both arms (and the default assignment in front as else arm), arms turned or not.
  Inverse of FgTryTailMerge 100b6d60. Offered only when a variable set in an arm is used behind, at most 30 lines. 82 stored texts: 1 better = exact (0x1404cc6e0 7 -> 0).
- **dup** (rcways.dup): a `goto L` replaced by a copy of the code behind L up to where the ways meet. Inverse of FgDoCommonTailMerge / FgDoCommonHeadMerge.
  36 stored texts with goto: none better, 19 the same rows. It only takes the goto out of the text (51 of our 158 stored texts keep a goto, 6 true sources do).
- **hole** (rcways.onehole): returns that differ in one address operand -> `V = X; goto L;` per arm and one return behind. Inverse of the copying of a small end (FgCodeMotion 10048d90, at most 20 bytes, read; and
  FgEarlyTailDup, named in rcalt.result, not read by me): the source has one statement that uses a pointer each arm sets. 0x141a51c10 29 -> 0 in the whole reader (together with `unshare all`; alone 38: it needs the search).

### 51.4. Tried without success, dropped

- Switch lowered as subtractions with a dead last compare (0x1424d4880; SwMdLowerSubSwitch 10155690): 7 of 40,000 functions (0.02 %). Dropped as too rare.
- 0x141896670 `if (0 >= n) n = 0`: four ways to write the clamp, all 4 rows; the difference is the register the result is computed in, not the test.
- 0x1410c4330 `if (size) v = data; else v = 0;`: both orders of the arms, 5 and 2 rows (2 before).
- `thr=0` / `thr=1` on the second-test families: not better than the rules of 2.

- 0x14133c5b0 (outside the list, 1 row: a `je` to a block that only jumps on): the flag form of the source (`result = true; break;` .. `if (!result)`) written by hand gives the same 1 row. Not solved.
- The two copies an inlined function leaves cannot be written in the caller (`a = v; b = a;` is collapsed before the tests are looked at, probed): hence the unsigned form of 2.4.

### 51.5. What is left on the list, by cause

- Inlined Find loops with a result variable each (0x140d1f820, 0x140a60cb0, 0x140eee710, 0x140df1050): ours shares the variable.
- Kept condition `b = false; if (..) b = true; if (b)` (0x14111dea0, 0x1408b0690, 0x14127da30, 0x141c601d0, 0x141c68f80): the assertion routes above remove the second test whenever both ways know the constant,
  so where the bytes still show the test something kills the fact or the value goes through a call; no general form found.
- Range check as two signed compares `6 > x || 10 <= x` against `(u4)(x - 6) > 4` (0x141a25520).
- `for (;;) { if (lo > hi) { mid = -1; break; } ..` against `while (v >= 0)` (0x141758d20).
- Constant-left compares (`0 >= n`) and `(x >> 31) == 0`: whether they change bytes was not checked.
- The volatile stand-in of a stored flag, registers, sum order, struct parameters: themes of the other agents.

### 51.6. Results on the list (47 functions of ag_flo.json)

- Whole reader (run/few.py, 18 s per function, two texts to start from; before = far2.jsonl): exact 0 -> 7: 0x14203d640 (`two`), 0x141b84d70 and 0x1421a5930 (`mcmp`), 0x140226a40 (`result into`), 0x1404cc6e0 (`fork`),
  0x140dbc9a0 (`share return`), 0x141a51c10 (`hole`). Sum of rows 931 -> 873. The unchanged modules (base2, same time limit) give 2, 2, 14, 3, 7, 2, 33 rows on these seven, so the gain comes from the changes.
  More rows than the stored run: 0x1424d4880 1 -> 3 (the unchanged modules give 3 as well: the stored text is of an older reader), 0x14188ab20 65 -> 68 (the unchanged modules give 65 in the same
  time: a worsening of the search, first text the same 86 rows; whether time or another way is the reason was not checked). 0x14086de60 54 with the unchanged modules, 48 now; 0x1408f54c0 32 / 30.
  Outside the list: 0x1412d9230, 0x140c31f90 (`retw`), 0x140895ba0, 0x142126450, 0x141c6d360 (first text) are exact.
- Vocabulary (run/vocab.py from the stored texts, before the rules `cont` and `below`): multiset of leftover lines 984 -> 987, in order 1,396 -> 1,319; none reaches 0 (before 0), byte-exact on the walk 0 -> 4. Lower:
  0x14203d640 3 -> 2, 0x1408c9cb0 5 -> 3, 0x140226a40 7 -> 6, 0x1424d4880 8 -> 2, 0x1404cc6e0 9 -> 5, 0x140dbc9a0 11 -> 7, 0x140942b60 31 -> 30. Higher: 0x1421a5930 16 -> 18 (a memcmp of 3 bytes written as 2 + 1, byte-exact),
  the four twins of 0x140d1f820 31 -> 36 (in order 65 -> 50: the walk took another way). The alternatives reach more functions than the count shows: 7 functions went to 0 rows with 2 to 7 leftover lines, because
  different lists give the same bytes. The distance to the one true list is a poor measure for forms the late flow makes equal.
- opttest 3000 77 waited 22 minutes for the lock and was stopped, so there is NO number over 3,000 random functions. Instead: 100 random functions (24-900 B, seed 77): none of the six rules changes a text;
  and the picked samples of 2 (0.22 % of the functions have such a second test, about half of these change).

### 51.7. Scripts (run/)

dtest.py N SEED (functions with a second test whose outcome is known, by disassembly), optlist.py LIST MAX OPTS (opttest over a list, no lock up to 100), few.py SECS ADDR.. / wrun.sh SECS (whole reader on up to 8 / on the list),
fewbase.py (the same with the unchanged modules, base2/), altgain.py KIND FILE (each alternative once on the stored texts), subt.py / subl (hand forms), side.py, truth1.py, disa.py, firstrows.py, rowkinds.py, leftcen.py, leftsub.py, deadsub.py, vrun.sh, flobase.py.
Traps: a module inserts its own folder into sys.path (a copied folder silently runs the old modules until the paths inside are changed too); `print` of Python on Windows ends lines with CR LF, a shell loop then gets addresses with a CR.


## 52. Calls: arguments, merged calls, object pointers of expanded members (agent cal; merged into rc (8e66c6c))
Merged into `rc/` on 2026-12-23. New module `rccall` (alternatives), changes in `rclow` (defaults `vtail`, `again`), `rcread`
(default `inner`, tests in the flat form, hook for rccall) and `rcsub` (CRLF file; early definition). Switches: options `inner=0`,
`vtail=0`, `again=0`; environment `RC_CALLS=0` (rccall off), `RC_ARITY=0` (argument counts off), `RC_SUBTOP=0` (early definition off).
Probes: `probes/cal1.cpp`, `cal2.cpp`, `cal3.cpp` (`run/pr.py FILE`).

#### 52.1 Routines read

- `FgEarlyTailDup` 1016b3f0 (runs only when optimizing for speed). The block in front of the exit is copied behind every way that jumps
  to it, if ALL references to its label are unconditional jumps, it holds no call and none of a few special tuples, has one or two
  instructions that count, and predecessors x instructions is at most 8 (half of it for size). It gives up as a whole when a predecessor
  ends in a marked tuple or a switch. So two copies of `store; return` at the end of two ways may be ONE store behind the join.
- `FgTryTailMerge` 100b6d60: takes the block that ends in a jump and the code in front of the jump's target, builds a dependence graph
  for both and takes equal ready instructions from the end; independent instructions may stand in another order in the two copies. Equal
  means the same machine instruction with the same registers (`FgMdInstrsMatch`; never for opcode 0x577). The copy in front of the jump goes.
- `FgTryCommonTailMerge` 100b4d10 / `FgDoCommonTailMerge` 100b4e10: pairs of jumps to one label, conditional ones are left out. Strictly
  backwards, stops at the first difference; merges what is longer than 2 bytes (size) or 20 bytes (speed), or a whole block
  (`FgTailMergeWithoutCheck` 10197990). All of them run after registers are given out.
- `LoCheckCallRetToJmp` 1016cfe0 (the test `LoFinalTryCallRetToJmp` makes before a call in front of the return becomes a jump). No jump
  when: the call hands over more than 32 bytes of arguments and the caller's own parameter area is smaller, or such a stack argument has no
  store into its place between the last call or branch and the call (69.7); the alias set of one of the call's operands holds a symbol of storage class 3, 4, 5 or 6 (a
  local or a parameter whose address is known); something behind the call sets anything but the move of the result between rax/xmm0 and the
  return register and back. How the end of a scope takes an object out of the alias sets: `ComputeReachesAndAliases` 101ca080 keeps a stack of
  symbol sets, see 68.7 (probes i6..i9).
- `NColCanRecalc` 1009ae10 (most of it read): a value may be computed again at its uses when all its definitions are the same instruction, that has no side
  effect and reads only registers that are not changed while the value lives, or constants and addresses. (For §34.7; the note is right.)
- `GdfInsertAssertion` 100bf0f0 (first half read): no assertion behind a compare one of whose operands is a temporary with a definition of its own (field at
  +0x18 of its symbol set); the note 30.1 is right.
- `NColPrioritizeCandidates` 10184d70 (for `arity`; formula in section 6.3, looked up again in the code): a lifetime over several blocks adds up,
  per block, appearances x (weight - block cost) x 8 and takes off the cost of the blocks it only crosses (in functions with loops each block's part is
  shifted left by twice its loop depth); one inside a single block has the number of tuples of the function minus its length. A parameter handed on at a call has one appearance more.
- Not read: `NColMdAddToPreferences` 10069010, `MdmFlagUnsafeForStackPackParams` 10072750, `LoFinalTryCallRetToJmp` 1016cba0 itself (only its
  test, above), `AddrModes` 10062620 (for the early pointer), the inliner.

#### 52.2 Defaults (the bytes decide)

**`inner`: an object belongs to the block that uses it** (`rcread.ended`). A call in front of a return is no jump while an object with an
address is in scope. The old rule put the declarations into an inner block only when something behind the block forbade it; now also when all
statements of an INNER block use the objects and another way ends in a jump. Probes: i6 (object of the function, other arm ends in a
call) `call g; add rsp; ret`, i7 (object in its block) `jmp g`; i8 / i9 the same with the object's block in front of the call.
Seed 77, 15,945 functions of 24..900 B: 24 texts change, exact 19 with / 0 without, 22 fewer rows, 0 more, none lost.

**`again`: a place read a second time in front of a call** (`Lift.again`, between `anew` and `found` in `vain`). A test whose outcome an
earlier test of the same register gives, and between the two a call or an interlocked operation, so that the value cannot be read again AT the
second test: the source read the place again IN FRONT of that operation, into a variable of its own, and tests and uses that one:
`if (v) { w = *p; if (--v->n == 0) { if (w) del(w); } }`. This is what the pointer of an expanded release function leaves. Before, the text
got a result variable (`w = v` / `w = 0`), which the assertion sees through: the test was missing. Where the value comes out of a call's result
(`v = *f()`), that result gets a variable. Probes n1..n5: one variable: one test; read again in front of the decrement: `test rcx,rcx` twice
and ONE load; a copy: one test; the FIRST test reads again: one test when the second is nested in it (two in some game functions, not used);
read again behind the decrement: two loads.
185 of 8,000 first texts lack a test of a register against itself that the game has; the rule changes 12 of them: 7 newly exact
(0x140db4840, 0x140db7b70, 0x140f21660, 0x14203b840, 0x14203d640, 0x14277c210, 0x140c6b230), 10 fewer rows, 2 more (by 2 rows each).
Seed 77, 15,945 functions: 22 texts change, exact 3 / 0, 16 fewer, 2 more (133 against 116, 20 against 19), none lost.

**`vtail`: a constant that goes through a register into the last store** (`Lift.vtail`). `mov cl,1; mov [m],cl; ret` / `xor cl,cl; mov [m],cl;
ret`: one store behind the join of a variable set on both ways, copied by FgEarlyTailDup. Probes: s4 (two stores of constants) `mov byte
[m],1` / `mov byte [m],0`; s5 (variable, one store) `mov cl,1` / `xor cl,cl`; s6 (store of `a == 0 && b == 0`) `mov cl,1` / `xor ecx,ecx`.
s1..s3: when the store ends the function without a test around it, all three are the same bytes (constants in the stores).
Seed 77, 15,945 functions: 2 texts change, rows the same: BELOW the threshold of 0.1 %; kept because 0x14128b670 (example of the theme) needs
it and nothing is lost. Can go without harm: `differ` writes the same form as an alternative.

#### 52.3 Alternatives (the bytes do not decide, or not visibly)

`rccall`; kinds in brackets. "First texts": 391 missed functions with at most 12 rows, random out of 8,000 (420 drawn, 29 exact by now).
- **[join]** equal last statements of both arms stand once behind the if, also when one arm leaves by the same return, and when one of them is
  `x = v` in the arm where v is known to be 0 against `x = 0`; `join 1`: only the last one. Inverse of the tail merges. Probes j1 / j2:
  the same bytes, registers of what stands in front may differ. First texts: offered 4, exact 1 (0x142628580 9 -> 0). End texts: 0x140cb6ee0
  4 -> 0, 0x14133c5b0 19 -> 1.
- **[differ]** last statements equal but for one value: a variable set in both arms and one statement behind them, or `c ? a : b` in the
  statement; the same for `if (c) return f(a); return f(b);`. First texts: offered 49, exact 2 (0x14071a010, 0x1408597b0). End texts:
  0x14128b670 5 -> 0.
- **[twice]** `v = c ? a : b; if (f(.., v))` to a call in each arm with the result in a variable, and `S(f(c ? a : b))` to a call in each arm.
  Probes: w1 (variable) `cmovne eax,r8d; mov edx,eax; call`, w3 (choice in the argument) `cmovne edx,r8d; call`, w2 (two calls) `mov
  edx,5; jne; mov edx,9; call` (merged by FgTryTailMerge): three different texts of bytes for constants; w4 / w5 with loads: the same
  bytes. First texts: 0 of 391; 0x1404cc6e0 9 -> 0 and in the whole reader 7 -> 0.
- **[comma]** `c && f(x)` to `c && (w = x, f(w))`: a computed argument of a call that a condition guards, or in the condition of a loop:
  no statement fits in front of it. Probes: c1 c2 c3 (no other call behind it) the same bytes; c4 (as argument) against c5 (variable in the condition)
  the two saved registers change places (`rbx, rdi` / `rdi, rbx`), as in 0x140e386a0 (first text 7 -> 0). The front end's tree for it: not verified in
  the code. First texts: offered 5, exact 1 (0x141ac7ca0 2 -> 0).
- **[arity]** the last arguments of a call that no other call stands in front of: dropped when they are the function's own parameters in the
  register they came in, added when the next parameters still lie in theirs. Probes a3 / a4 (`mk(d)` / `mk(d, s)`, both used later): the
  registers of the two copies change places (`rsi, rdi` / `rdi, rsi`); a1 / a2 (one of them used later): no difference. So the count shows
  only where two or more values compete. Seen with the recorder (`run/arprio.py 0x1417338a0`): one argument: a0 rank 152, a1 136 (4
  appearances), a0 is served first; two arguments: a1 160 (5 appearances), a0 136, a1 first, as in the game (10 -> 2 rows). First texts: offered in 108 of 391 (add 78, drop 53); of 95 tried 6 have fewer rows, 1 exact
  (0x140339720 12 -> 0, one argument more), 0x1417338a0 10 -> 2. End text 0x140c8f170 10 -> 3.
  In the three examples of the brief (0x140db4840, 0x14203d640, 0x1422cade0) the arguments are NOT what is missing: the true sources keep
  0 rows without them.
- **[held]** the value of a local with an address is read once into a variable that is used behind calls. First texts: offered 10, none better;
  0x140db4840's vocabulary text 5 -> 0. The weakest of the kinds.
- **`name` / `share` / `keep` in flat tests** (`rcread.spans` knows `if (C) goto L;` and `if (C) {} else goto L;`): 0x140e386a0 7 -> 0.
- **early pointer** (`rcsub.routed(top)`, only for functions that save a register nothing names, 322 of 8,000, 179 of them missed): the
  pointer to the member object is made where its base gets its value, not in front of the first use: the `this` of an expanded member
  function whose other arguments were computed behind it. Probes cal3.cpp: made directly in front of its first use t7 u7 v7: no register;
  at the top t8 u8: `mov [rsp+8],rbx` or rdi saved and never named; x7 x8: also in front of the first use when the base is used later.
  60 missed functions with such a register: one variable makes 9 exact with it, 7 without; better in 4 (0x1421c2340 25 -> 8 rows,
  0x14128b670 3 -> 0, 0x140ae0820 11 -> 0). Time 23 s against 15 s.

#### 52.4 Measured on the list (47 functions)

**Vocabulary test** (`vocab`, start texts far2, against voc1.jsonl; all 47 start at the same distance): leftover lines want + have 769 -> 729,
11 functions fewer, 3 one line more (0x14228cc20 and its two twins; the reader itself has 2 rows there, before and after), functions at 0: 0 -> 2
(0x1422cade0, 0x140db4840); the end texts of the walk 1,677 -> 1,607 rows, exact 0 -> 3 (0x14203d640, 0x140cb6ee0, 0x140e386a0: exact with 2, 2 and 1
lines left over, so both lists give the same bytes). These are rows of the walk that is led by the true list, not results of the reader: 0x140cb6ee0 is
now within the vocabulary (unshare loads + loop in + join) but the search still ends at 2 rows. The steps only help together
(`run/coupled.py`): unshare alone 15 rows, loop alone 3, join is not offered without unshare; unshare + loop 4, unshare + join 5, all three 0.
Biggest gain 0x140803230 33 -> 18 (five `join`). Texts tried 17,089 -> 17,479; 516 -> 825 s with four other agents on the machine.

**First texts** (47, base against copy, `run/firstof2.py`): 3 change, rows 1,580 -> 1,571, exact 0 -> 2 (0x140db4840, 0x14203d640), 0x14128b670 8 -> 3.

**Whole reader** (`oneall`, 25 s, 47 functions, against the stored far2): rows 780 -> 740, exact 0 -> 5. far2 was made by an older state of the
reader, so the 10 functions of the first 32 that differ were run again with the unchanged base of this copy (`run/onebase.py`, `oneof.py`):

| function | far2 | base | now | by |
|---|---|---|---|---|
| 0x140db4840, 0x14203d640 | 2 | 2 | 0 | `again` (first text) |
| 0x140e386a0 | 2 | 2 | 0 | `comma` (+ unshare loads) |
| 0x1404cc6e0 | 7 | 7 | 0 | `twice` (+ keep) |
| 0x14128b670 | 5 | 5 | 0 | early pointer (`top`) |
| 0x140c8f170 | 10 | 10 | 3 | `arity` 2 -> 4 (+ choice at the use) |
| 0x14099cb00 | 31 | 31 | 33 | WORSE: the path to 33 has an `arity` step 2 -> 1; same in a repeat |
| 0x1401ac2d0 | 22 | 9 | 9 | not from these rules |
| 0x141a51c10 | 29 | 33 | 33 | not from these rules |
| 0x1424d4880 | 1 | 3 | 3 | not from these rules: the base reads a `switch` where far2 had tests |

Cost: 80,020 -> 96,385 texts tried over the 47 functions (+20 %), 1,130 -> 1,713 s (four other agents on the machine, so the seconds say little).
No control run: 0x14168be70 158 -> 150, 0x1410b6b90 59 -> 58, 0x14086de60 50 -> 49 (cause unknown). Functions with the same rows as far2 were not run
with the base either: a gain of the base that these rules undo would not show.

**Trap for measuring:** the modules in `base/` name `<copy>/rc` as their path. With `base/` on `sys.path` only the first module comes from there, all others
from `rc/`: the comparison "base against copy" then shows no difference at all. `run/mkbase.py` makes a folder that is true to itself.

#### 52.5 Tried without success

- `vtop`, a default that puts the pointer at the top when its base has no use of its own behind the first reference (what the probes t7 / t8 / x7
  suggest): 322 functions, 23 texts change, exact 0 with / 20 without. The constructors have the pointer in front of the first use. Taken
  out; only the search tries both.
- Argument count steered by the recorder (`rcreg.study`, as `rcread.directed` does for objects): when the lifetime the game served first is
  a parameter that a call could hand on, add the argument; when the root is one that is handed on, drop it. 95 functions with such a choice
  (`run/dirtest.py`): 41 have other instructions, so there is nothing to compare; 32 have a root; 3 proposals: 0 fewer rows, 1 more (12 -> 27),
  2 equal. Taken out. In 0x1417338a0 (10 -> 2 with the argument) the root is of the class `window`, not `order`.
- First test reads the place again, variable kept (`v = *p; if (*p) ..`): exact in 0x140db7b70, 0x14277c210, 0x140f21660, 9 rows in 0x14203b840,
  one test in the probe n3. The reading in front of the operation is right in all five.
- 0x141896670: `f(v < 0 ? 0 : v)` as in the true source: rows unchanged.
- 0x140226a40: other ways to return the result (`return 1`, a member set by the call, a separate variable): 12, 9, 16 rows against 3.
- 0x140379b50 (lock object on the stack: `if (lock.p) lock.p->Unlock()` with p = this, tested although the accesses in between prove p != 0): a
  struct with one pointer, or a copy of the parameter: test still missing. The true source has a class with constructor and destructor.
- 0x1422cade0: single moves of the stores: 5 rows each.

#### 52.6 Open

- `if ((u1)(x == y) == 0)` and `sete al; test al,al`: 0x14068f550, 0x1413a47c0, 0x142768000: an expanded `operator==` whose bool is tested, in
  the group "game has a test that ours lacks" (type agent).
- Which signature evidence proves an unused argument: `passes` / `sits` give nothing in the six functions where the count matters; the order of
  the saved registers does (one appearance more, NColPrioritizeCandidates), but only where the instructions already agree; see the failed try above.
- 0x140cb6ee0: three forms that only help together (see 52.4).
- When exactly `AddrModes` folds the pointer back in front of the allocator (t7 against x7): not read.


## 53. Float code (agent flt, merged on 2026-12-23; the agent was stopped before its final report)
Routines are given with their address in c2.dll 17.00.61030 (x86_amd64). "Read" = the routine was read; "probe" = a compiled test shows it.

### 53 F1. The fp mode of a function is a fact of its object file (option: environment RC_FPMODE, 0 = old guess)
The debug information of the game (`local/game/pdb_1_10_163/Fallout4.pdb`) holds the command line of 3,869 of 4,245 object files
(S_BUILDINFO -> LF_BUILDINFO, item 4 "command arguments"). `modflags` -> `data/flt_mods.json`, `fpruns` maps the code
ranges (section contributions) to the mode -> `data/flt_fpruns.json` (1,083 runs).
| units | command line | code |
| --- | --- | --- |
| game, engine, Havok | `-O2 -GF -MD -GS- -fp:fast` / `-Ox -Ob1 -Oi -Ot .. -fp:fast -fp:except-` | 268,545 contributions, 37.5 MB |
| Scaleform (149 + 44 files), 1 other | `-Ox -Ob2 -Ot -GF -MT -Zp8 -GS -Gy -fp:precise -GR-` | 42,994, 4.0 MB |
| C runtime (29) | `-O1 -Os -Oy- -GS -MT` (no fp switch = precise) | small |
| 376 without command line | umbra, BNet / Ugc SDK, png, xaudio .. | unknown |
The rule the reader had (`rcbench.flag_sets_of`: "a comis without parity jump = /fp:fast, else precise first") is wrong both ways:
- order tests (`comiss`) never have a parity jump, in precise mode either (probe `run/p/rel1.cpp`, 96 cases): precise files with an order test got
  /fp:fast (0x1428edd00);
- a function with float code but without a compare got the precise set first, though 9 of 10 files are /fp:fast (0x142aef1d0: `sqrtf(c)` is
  inline only under /fp:fast).
`fpmode(addr)` in rcbench now returns fast / precise from the table; "?" (no command line): an equality test without parity jump = fast, else
precise. `fpset` corrects the flags of a known source as well (a source can match under both modes).

### 53 F2. Literal or variable is settled by the public symbols
`__real@xxxxxxxx` / `__real@xxxxxxxxxxxxxxxx` / `__xmm@..` publics name every literal; any other read-only address is an object of the program.
`datasym` -> `data/flt_datasym.json` (`lit`, `sym` = name, size, type, `pub`). Of the 690 4-byte addresses 32 are objects
(368 of about 20,370 references): CombatPath::DEFAULT_RADIUS (131), CELL_WIDTH_FLOAT (48), NiQuatTransform::INVALID_SCALE (30) ..
"The lowest address of a value is the literal" fails for 4 lowest addresses that are objects and 6 later ones that are literals.
Code of a literal against a variable (probe flt1.cpp, both modes): a literal is a memory operand at every use (never a load of its own that several
uses share, except a register across a loop), the right operand of a product; a variable is loaded once for two uses, loaded again behind stores and
calls, and stands on the left of a product when written there.
Wired: option `flit` (default, "0" = off): `Lift.fload` prints a read-only float at one of these 40 addresses (`fvars` ->
`data/flt_fvars.json`, 32 of 4 and 8 of 8 bytes) as a memory place (`DAT_x`), not as a literal. A file without symbols (rcpe.EXT) has no such
table: there the evidence is only the use (a load of its own, shared by two uses inside one block and not hoisted out of a loop).
`static const float K` read directly is folded to the literal by the front end; extern const float and extern float give the same code.
Measured, 1,000 random float functions (seed 77): 9 texts change, fewer rows 7, more 1 (0x1407c1fe0 50 against 46), same 1; exact 1 with, 0
without; none lost.

### 53 F3. Order and relation of a float compare (option `fcmp`, default, "0" = off)
Routine: LoCmp 101860b0 with LoCorrectRelativeCCForNanCompare 10186360 and Tuple::SwapSrcs 10186340. Read, all branches probed (`run/p/rel1.cpp`,
6 relations x register / memory x 4 surroundings, `cm1`..`cm3.cpp`: values, pointers, literals; both modes).
- fast: the operands are exchanged (relation turned round) when the first one is read through a pointer (leaf kind 6), or when it is a float literal
  and the second one is not read through a pointer. Compares whose value is used (setcc, cmov): corrected on 2026-12-24, see 66.6.
- precise: exchanged so that the jump is not taken on an unordered result with ja / jae or taken with jbe / jb: the greater side is always the first
  operand (`a < b` = comiss b,a; jbe). `==`, `!=` stay as written, with jp.
So the unordered bit of the branch (0x546 + 0x20, `ifN` in the lists) changes no code under /fp:fast; the brief's example "comiss b,a; jbe = a < b
also under /fp:fast" is the precise form. The writer now: register, register: as it stands; `movss r,[X]; comiss r,[Y]`: `Y OP' X`; literal first:
exchanged; precise: negated relation.
Measured, 1,500 random float functions: 31 texts change, exact 9 with / 0 without, fewer rows 24, more 2 (0x14086b250 94 against 63, 0x1428ac110
65 against 64), same 5.

### 53 F4. A float result nobody reads inside (option `fret`, default)
A value made in xmm0 for the exits alone is the result: optimized code computes nothing in vain. The old test (`leftover`) looked at rax only and made
such functions void. 1,500 functions: 4 texts change, exact 4 with / 0 without. Not verified in the code (an argument, not a routine).
Option `fcall` (default): every exit hands on the result of a call, and the lifted code of all called functions (up to 2,000 bytes) makes theirs in
xmm0: float here too, unless (both conditions were missing at first, see "Fresh samples") rax is set by a statement of this function that only the
return reads (`comiss xmm0,x; seta al`, `mov rax,rbx`: the result is there), or xmm0 is undefined on one of the ways.
1,500 functions, corrected: 29 texts change, rows differ in 4 (2 families), exact 4 with / 0 without, more rows 0. Not verified in the code.

### 53 F5. `v -= K` under /fp:fast (option `fsub`, default)
Read: Opeq 1004dde0 -> opeq_tuple 1004de80, called in dop2_PreLowerGlobalOpts 1004ef00 behind the last OptFuncExpr. An assignment whose target is a
register candidate and whose value holds the same variable as an operand becomes the two-address form `v = v op rest`; a difference counts as the sum
with `0 - K` (nop_const 1004cef0 folds the literal to -K); opeq_optimize 1004cfb0 turns `v += (0 - a)` back for variables; deep_opeq 1004e1d0 turns
`v + a + b` into `v += (a + b)` for integers only (floats need FPMOperationIsAllowed(1), false in both modes: probe oq2.cpp).
So fast: `v -= K` is `addss v,[-K]` with ONE variable on both sides (probe oq3.cpp; also `v = c ? v - K : v` and double); a `subss v,[K]` proves two
variables: `X = v` in front, `X = X - K` is wrong, `X = v - K` right. The writer: `v = v - K` in a block with one way in that ends in a branch and
one way out becomes a new variable X with a copy in front of the branch and the difference into X; all readers reached are renamed. Left alone
where a reader would see both.
1,000 random functions: 2 texts change (15 against 19 rows, 142 against 136); list: 0x140493df0 3 -> 0 rows, 0x1400fa240 6 -> 2.

### 53 F6. The type of a frame object that only float code touches (option `fobj`, default)
A frame object of 4 / 8 bytes whose accesses are all float ones is declared f4 / f8 (it was s4 read through a cast). Probe fo1.cpp: an f4 local whose
address is passed gets a constant through xmm (`movss xmm,[lit]; movss [x],xmm`), an s4 local through `mov dword ptr [x],imm`; other xmm numbers.
The routine is not named: not verified in the code. 1,000 random functions: 20 texts change, exact 4 with and without, more rows 1 (68 against 65).

### 53 F7. A float value that stays in front of a branch: member of a local struct (option `fld`, default; "all" also inside one block)
Read: GoptSingleUseCopyProp 1010c770 with GoptSingleUseCpropUse 1010d710, GoptSingleUseCpropDef 101a7ba0, GoptSingleUseCopyPropLegal 1009b880
(ItfMovableInRange). A variable with one definition and one use is put into the use, also across blocks, when its value can be moved there; definitions
and uses are counted at the BASE symbol (symbol + 0xc), so two members of one struct are never single, a struct with one member is (probe sk1.cpp:
`f4 x = a[0] + k; f4 y = ..` are computed in the later blocks, `V2 q; q.x = ..; q.y = ..` stay in front).
The writer: a float variable with one definition and one reader in another block that could have been moved (`stays_put`: no variable of the value set
again, no store that can hit its memory, no effect on the way, not into a loop) was a member; the values computed next to each other become one struct.
1,000 random functions: 45 texts change, exact 2 with / 1 without (0x1404c7810 0 against 7 rows), no more rows anywhere, same 44: scalars and
members give the same bytes most times. List: 0x140107000 8 -> 0 rows (with fobj).

### 53 F8. Operators of point and vector classes (axis `vec`, module `rcpoint`): the strongest form of this theme
Why the scalars of the lifted text are wrong: `r = a + b - c` on NiPoint3 runs operator by operator, every operator returns an object, and members of one
object share a base symbol. GoptSingleUseCopyProp 1010c770 counts definitions and uses at the base symbol (F7), so a member is never put into its reader;
a scalar of its own always is. Read: the reason. The order of the operators, members and copies below comes from probes (`tbody.py` on 0x14098a4f0,
0x1409952f0, 0x1409a1b30), not from the code.
The writer looks per block for components of one form whose places lie 4 bytes apart (`Vec.vec`: memory, three variables, one shared value, or an operator on
such; the operands of + and * may be exchanged per component):
- three (four, two) float stores next to each other of one form; sums of two or three products of one form (dot, length);
- every operator below the last one becomes one struct variable, set x, y, z where the first load of its own stands;
- a loaded component with several readers is read again from memory by each of them; a component that is stored and read further on is read from the place it was
  stored in; a load made only for a store into the same object goes to that store;
- the stores into one object stand in the order of the places (suffix minimum of the old positions);
- three variables that live from block to block become the members of one struct (`variables`).
Values: "" = by the kind of the vectors (`choose`): results of one operator only -> "2", an operator that another one reads -> "1", only sums with an inner
operator -> "3"; "-" = none; "1" = one object per inner operator, the result is built in its place (`NiPoint3 p(a + b)`); "2" = the result is an object of its own
too and copied to its place afterwards (`p = a + b`); "3" = only values with several readers are objects; "0" = off.
Safety: `Does` numbers the values of a block before and after (stores with the stores in front of them that may alias, effects in order, variables read
elsewhere); a block that no longer does the same is put back. It found 4 wrong rewritings in 50 functions (objects of the frame taken for one object, a store in
front of the definition of its value); they are repaired, none is put back in the same 50 now.
Two neighbouring floats alone (13 functions of 202) prove nothing: "-" is the first value there ("" gave fewer rows in 2, more in 4).
Measured on 1,500 random float functions (seed 77): 203 have such vectors (13.5 %), 202 lifted. First text exact 4 without, 45 with the default, 46 with the best
value; fewer rows 83, more 27, same 92; sum of the rows 9,369 -> 8,135 (best value 7,703). By value alone exact: "1" 20, "2" 28, "3" 8.
READ THIS WITH IT: the 41 newly exact functions are copies of 16 forms (same mnemonics), 38 of them from one region of the game (0x140989000 - 0x1409b1000);
the 202 functions are 114 forms, 20 of them exact now, 4 before. The default was chosen on 159 of the 202, and 21 of the other 43 are copies of forms among
those 159: on the 22 that are not, exact 1 with / 0 without, rows 1,108 / 1,111. "Fresh samples" below says the same: a strong rule for this family of
templates, a small one elsewhere, and the first text is worse in some functions (axis value "-" keeps the old text).
7 of the 203 have a block that `Does` put back.
ag_flt_first (misses of the first text): 48 of 211 have vectors, 19 exact with the best value.

### 53 F9. A value on both sides of a conditional move (axis `split`: "" as cut, "1" in front, "2" in the reader)
SsaSearchCmovs turns a small branch into cmovcc, what stood in front of it and behind it is one machine block then, and the scheduler mixes both. The lifter
cuts the block at the cmov, so `len = sqrtf(x * x + y * y + z * z)` in front of `p = local ? &buf : ptr` came out as three products in front and the sum
behind, and F7 even made a struct of them (wrong: only a cmov between, now left out there). "1" puts the statement in front of the branch when it has several
readers, "2" puts a value with one reader behind the branch into that reader. Known true list: 0x1408f54c0 needs "1" (vocabulary 36 -> 29 lines).
Frequency: 16 of 100 random float functions with a cmov (246 of 1,500 have one), 12 of the 16 are copies of two templates (871 and 648 bytes: 0x1408f54c0,
0x140942b60). No function exact by it alone; rows of the first text mostly rise (60 -> 69, 42 -> 46), because the other differences of those two
templates (bit field `count : 31, flag : 1`, one variable for the re-read count) are still there. Not verified in the code beyond the lifter's own rule.

### 53 F10. Floats left in argument registers of a call (axis `xleft`: "", "1", "0")
A virtual call without a known prototype: a float in xmm0..3 counts as an argument unless something reads it (`rcdec._call_args`). xmm0 is never the first
argument of `p->f()` (default, "0" = off): the object is in rcx. "1": a float another instruction in front of the call reads is no argument.
0x140df36e0: 11 rows, with "1" and vec=3 exact. 160 vector functions: 4 texts depend on it; 0x14210cad0 is exact only with the float as an argument,
so it stays an axis.

### 53 F11. fabs in a precise file, and the mask of fabs loaded in front of a loop (option `fabs`, default, "0" = off)
Read: MscQuestionToAbs 1018ed30: a question (0x552) on `<`, `<=`, `>`, `>=` (not `==`, `!=`) against zero, one arm the negation (0x516) of the value compared, the
other the value itself, all three the same leaf: becomes the abs intrinsic of the type. Probes fa1.cpp, fa2.cpp, both modes: under /fp:precise fabsf(x), fabs(x), abs(x)
and (f4)fabs((f8)x) all give `cvtss2sd; andpd; cvtpd2ps`, only `x < 0.0f ? -x : x` of a variable gives `andps xmm,[7fffffff..]`; `if (x < 0) x = -x`, `x * -1.0f`
and the ?: on a memory place read again stay branches. Under /fp:fast all forms give andps. So in a precise file the mask on a float is written as the ?:.
Second part (an old fault of the reader that the true flags bring out): the mask loaded by `movss xmm6,[mask]` in front of a loop has no reader once its andps is
written as fabs, and `unread` took it for a volatile read (`DAT_142c48f30;`): left out now.
1,500 random float functions: 13 texts change, 11 forms, exact 2 with / 0 without (0x140d1bd20 11 -> 0, 0x1400c4eb0 9 -> 0), fewer rows 10, more 1 (0x141bee970 107
against 63: the false volatile read kept the compiler, and the reader, from putting the three fabs into one expression). 0x142397920 4 -> 0.

### 53 Fresh samples: the reader as it was copied (flt/base) against the reader now (`run/fresh.py`, each with its own flags)
First text, random float functions of 24-900 bytes behind the 1,500 of seed 77, functions of my lists left out.
| sample | functions | exact | newly exact | lost | fewer / more rows | sum of rows |
| --- | --- | --- | --- | --- | --- | --- |
| 1 (found the faults of `fcall` and `fabs`; rules corrected after it) | 433 | 153 -> 161 | 12 (8 forms) | 4 | 39 / 19 | 12,614 -> 12,229 |
| 2 (drawn after the corrections, nothing changed since) | 477 | 176 -> 191 | 16 (14 forms) | 1 | 45 / 17 | 11,865 -> 11,630 |
| 2, only forms that no list had | 320 | 72 -> 77 | 6 | 1 | 28 / 11 | 9,698 -> 9,682 |
Sample 2 by size, exact: 24-60 bytes 120 -> 121 of 128, 61-120 23 -> 25 of 59, 121-300 27 -> 39 of 130, 301-900 6 -> 6 of 160.
Lost: 0x141249b50 (0 -> 21, `vec`; exact again with vec=-). Of the 17 with more rows 14 come from `vec`, one each from fcmp (0x1400cbc10 5 -> 11), flit (0x140497320
39 -> 41) and the flag table (0x142330a60 70 -> 78, a precise file that the old guess called fast).
What sample 1 showed and the tables of single options had not: `fcall` lost three functions (0x1407c73f0, 0x140481820, 0x1427d3a10), the flag table one (0x142397920).
Tables of one option on functions the rule was built on do not show such faults; a before / after of the whole reader on functions nobody looked at does.

### 53 Forms seen, not written yet
- `return v <= 0.0f ? 0.0f : sqrtf(v);` as ?: of two values gives exactly 0x140990890 and 0x1409908c0 (two exits, no common return).
- `_mm_cvtss_f32(_mm_sqrt_ss(_mm_load_ss(&x)))`: x is written to the frame and read back by sqrtss (`movss [x],r; movss r2,[x]; sqrtss r2,r2`, or sqrtss r,[x]);
  sqrtf gives sqrtps r,r or xorps r,r + sqrtss r,x. Probes sq1.cpp, sq2.cpp. 0x14169dd70 (true source), 3 of 1,500 random functions: below 0.1 % of all.
- sqrtps against xorps + sqrtss (and cvtps2pd against cvtss2sd) depends on whether the upper part of the source is known (movss from memory: yes, a parameter: no);
  the texts agree with the game there without a rule (16 functions looked at, none differs only by it).
- `xor cl,cl; and cl,0FDh; mov [x],cl`: a flag cleared in a byte that was set to 0 before; the compiler did not fold it. Six small texts (bf1.cpp) are all folded.
  0x1409ac860, 0x140998820, 0x1409983e0, 0x1409a6050, 0x1409a6980: 32-35 rows each.
- a copy of a point through a pointer to the object (0x140ffa940, 6 rows); an argument 0.0f and a member 0.0f from one register (GrgAvoidFpConstantLoads).
- a by-value copy of the object first (0x14099cb00: 31 -> 20 rows in the whole reader).
- the 648 and the 871 byte template: about 2.5 % of the random float functions of 1,500 are copies of the two.

### 53 Tried without success
- `fld=all` (members also for values whose reader is in the same block): no change on 48 vector functions.
- `split=2` as default: rows 42 -> 53 in the 648 byte template although the text is nearer to the true one, 40 -> 56 in 0x1423fad70; 60 -> 55 in the other one.
- clamp and min / max written in five ways (?:, if, two ifs, references): one code for all but the references (lea / cmov / movss [rax]).

### 53 Routines read
- GrgAvoidFpConstantLoads 1016ad10: a move (0x159) of a float or vector constant to something that is not a register becomes an integer move of the
  bit pattern (`mov dword [m], 3f800000h`); a register destination only under a thread flag.
- CmdIdentifyImmedCandidates 10067bc0: integer constants and addresses may become register candidates; of float / vector constants only an all-zero one is
  put into a temporary (0x510), other float literals are passed over: that is why a literal has no register over several uses.
- NColMdCanReplaceCandWithMem 100cb900: a use may take the memory operand only if the symbol stands once among the sources; when it is the destination
  too it must be the first source of a commutative opcode and not float, double or a vector up to 16 bytes: the left operand of a float sum or product
  keeps its register.
- NColMdNoFoldBenefit 100cb140: partly read.


## 54. Struct and block copies, frame objects, memset (agent agg, merged on 2026-12-23; the agent was stopped before its final report)
Changed `rclow`, `rcread`, `rcmem`, `rcalt`, new `rcagg`. Probes `agents/agg/probe/a1.cpp .. a7.cpp`.
Own scripts in `agents/agg/run/`: aggcen, aggruns, agghid (censuses), aggone / aggdist / aggread / aggvar / aggopt / aggrv / aggmm (tests), ttry (edits of the TRUE source).
"read" = the routine was read in local/c2decomp; everything else says how it is known.

### 54 A. An object on the frame whose address lives on in a register (option `fvol`, "0" = old)
`c ? f() : T(1)` of a class type: one arm leaves the address of the callee's result, the other the address of an own temporary;
behind the join the object is read through the register. `Lift.framevol` (a store into the frame nobody reads = a volatile local) took the
first store of the temporary (`raw = 0`) for a volatile cell, which hid the object from the test at the end of `__init__` ("an address that lives on
in a variable: an object after all"), and `dead` dropped the second store (`code = 1`). Now a cell whose address is taken anywhere is left alone,
the restart makes it an object and every store into it stays. No decision of c2: a defect of the lifter.
Probe: the true source of 0x1414447f0 (EntryResult(1): union { u8 raw; u4 code; }). 1 -> 0 rows, same for 0x1413a9530, 0x1413d3410, 0x1414440f0, 0x141444770.
So the "constructed flag" of this family is no flag: it is the value 1 of a 4-byte member of an 8-byte result object that was set to 0 first.
Measured on the 39 functions with that pattern (agg_flag1.json): 18 texts change, exact 5 with, 0 without; fewer rows 7, more 0.

### 54 B. A class value read for nothing (option `volk`, "0" = off), default
`*f(a);` with a volatile class, or a by-value argument nobody uses, leaves one dead load. RdrAddVolatileAssignment 101a9110 (read) gives the unused
value a temporary: a struct (type class 6 / 7) becomes tuple 0x527, a number tuple 0x511. In the allocator the class temporary has the lower number
and is served first, so it gets rax; for a number the address is served first and the value finds rax not free long enough (rcx).
Condition: dead load of 4 or 8 bytes, no index, base register rax, result register rax -> `*(volatile B8*)X;` / `*(volatile B4*)X;`.
Any other base register: both forms give rax, nothing is decided, the number stays (probes a5.cpp, a6.cpp).
Census of 8,000 functions: 31 dead 8-byte loads (12 missed), 100 dead 4-byte loads (1 missed); the rule applies to three missed ones:
0x142502540 7 -> 6 rows (whole reader: exact), 0x1403919b0 3 -> 2, 0x141cb1ed0 38 -> 37.

### 54 C. An object returned by value (option / axis `rv`: "" = by the evidence below, "0" never, "1" also for a0 without a record)
Source `W f(..) { W r; r.x = ..; return r; }`. The hidden pointer is no pointer parameter for the compiler: a store through it hits nothing that is
read through a parameter or a global, so loads cross the stores and `mov rax, <pointer>` stands early. The reader wrote it as a pointer parameter that comes
back; then every store ends the values read through the other parameters (load, store, load, store one after the other).
Probe a7.cpp: POD, class with constructor, `return W(..)` and a named result give the same code; a local struct copied whole or `*p = W(..)` does not
(all loads first). In the first list the pointer is P (POD) or P0 (constructor). The routine that gives the hidden pointer its own points-to class:
NOT READ ("not verified in the code"), the behaviour is from the probe.
Lifter: `hidden`, `result`, `root`, `alias`; text: `rcagg.returned` (signature with the class, `struct Q_ { .. }` for a member function), `rcagg.lined`
(neighbouring stores into the result sorted by offset).
Evidence for the default: the debug record names a hidden result, or (a1 returned by a member function) a value was moved over a store that the old
rule would have kept in place. a0 returned without a record is almost always `this` of a constructor or operator=: only the axis.
Measured on the 137 functions of an 8,000 sample that return a1 or have the record: 47 texts change, 3 newly exact (0x1421b0770 2 -> 0, 0x1421fa680 9 -> 0,
0x141a50060 3 -> 0), none lost, 4 others better, 4 worse (0x141a07300 43 -> 84, 0x1419f4270 29 -> 38, 0x141f18300 28 -> 32, 0x140e0f130 34 -> 36; in the first two
16-byte loads change).
a0 without a record, form forced (450 of 918 functions, 419 texts change): exact 338 as pointer, 315 by value; one function only by value (0x141a1d4a0, 20 -> 0).

### 54 D. 16-byte copies: members or intrinsics (option / axis `mm`: "" by the registers, store, both, load, copy, 0)
`*(__m128*)a = *(__m128*)b` against `_mm_store_ps(a, _mm_load_ps(b))`: the same two instructions, but each intrinsic leaves a place-holder tuple behind.
NColDeterminePhysregAvail 10069570 (read): a caller-saved xmm register is handed out at once only when it was free for 3 tuples (integer registers: 1).
Between two plain copies it was free for 2, so neighbouring copies take xmm0 and xmm1 in turn; between two intrinsic copies it was free for 4, so every one takes
xmm0 (allocator record of probe a2.cpp; only when load AND store are intrinsics).
Default: neighbouring copies (at most 3 instructions apart) that all go through one register -> intrinsics. Otherwise the axis.
Measured on 165 functions with 16-byte accesses (agg_mm.json), the form forced for all of them: exact plain 17, stores by intrinsics 18, loads 17, both 11, copies 11;
fewer / more rows than plain: stores 31 / 14, loads 26 / 28, both 41 / 44, copies 7 / 14. So no form is right in general: an axis.
Newly exact by one of them: 0x141ef16f0, 0x141768ee0. The default: 0x140488200 9 -> 2 rows, with one exchange of statements 0.

### 54 E. A struct copy cut into copies of its members (alternative, kind `whole`, "fields ..", "fields f4 ..")
LoMBAssign 10045f80 (read) keeps a struct copy as ONE tuple (0x525) up to Lower and cuts it there: 1, 2, 4, 8 bytes = one plain move (LoTrulySmallMB 10046470);
16 bytes with both sides 16-aligned = one xmm move stored with movdqa (LoIsXmmMbMove 100464e0, only its first 120 lines read); otherwise the block-move
intrinsic through CgiMemcpy 10152e80 or, for size, rep movs. CgiMemcpy (read) asks CgiBestBlockIntrinExpansionMethod 101533f0 (read) for one of 7 methods
(0 unrolled moves, 1 unrolled xmm, 2 / 3 rep movs, 4 call of memcpy, 5 / 6 loops).
So the code of the copy itself is the same; members copied one by one differ in what the optimizer knows: a member read again behind the copy needs no load,
and the addresses are values of their own. The reader only had the way from members to the struct. An address that is more than a variable and an
offset gets a pointer first (`p = &a[n]; q->x = p->x; ..`): without that the list gets longer, not shorter (0x142329870 14 lines against 6).

### 54 F. 4-byte copies from place to place as floats (alternative, kind `copyf`)
A float that only goes from memory to memory moves through an integer register (probe a1.cpp: direct copies, copy constructor, operator=), so the bytes do not
say it. Runs of neighbouring copies, or all of them. The routine that turns the float move into an integer move was not found ("not verified in the code").

### 54 G. A local object built member by member and copied whole (alternative, kind `built`; "built", "built early", "built first")
`Capture c(a, b, &r); .. p->capture = c;` or `*p = T(x, y);`: the values are set into the members of a local struct, the struct is copied at the place of the last
store. The members end up in registers (each member is a variable of its own), what differs is where the values are set: "early" = in front of the call
before, "first" = as far up as their values allow, over statements and whole blocks (the null test behind an allocation).
Probe a3.cpp: with a call between building and copying, the whole copy stores in order, separate stores are reordered by the scheduler.
0x140242040 (std::function from a lambda with three captures): the list becomes the true one, the whole reader reaches 0 rows (5 before).

### 54 H. A value that stays in its variable although it is used once (alternatives, kinds `early`, `thru`, `object`)
`m.transformPosition(v, v); .. *p = v;`: GoptSingleUseCopyProp 1010c770 moves a value to its only use, across other statements too. Its candidates are collected by
GoptSingleUseCopyPropRebuildCandidateList 1009b790 (read): assignments (tuple 0x510) whose target is a symbol operand of kind 2. A variable that is set
through its address (an out parameter or `this` of an inlined function) is no candidate; that its operand has another kind there is by probe, not read.
`keep` does this for numbers (`v = v ? v : v`), for floats and vectors nothing did. Tested on 0x141e913f0: a new variable, a small struct, the value written back
into its operand: all taken back, same list; `(&v)[0] = E;` or a pointer: list right but for the order of two lines, 51 -> 27 rows.
"value first": the stored value is computed further up into such a variable; "back into v": into the variable it was computed from; "v set through its address".

### 54 I. Changes to existing alternatives
- `rcalt.values` did not see `if (c) return X;` on one line, so a function with that short form and one plain return got no `result` alternative at all.
- new `result in vN`: the variable of the last return takes the values of the other ways out too. 0x140226a40 3 -> 0 rows, with if / else instead of jumps.
- `rcread.name`: when the named expression is also the place stored to (`*p = *p - 1`), the store was renamed as well and got lost. The walk of the vocabulary
  test had used that in 0x142329870: part of its 7 leftover lines before was this wrong text.
- `rcmem.reach_`: `this` reaches what a parameter reaches.

## 55. A value with two sources: compiler temporary or variable of the source (read 2026-12-24)

A value that is set on two ways and read behind the place where they meet is, in the first list, either a variable of the source (symbol kind 4; `if (c) v = A; else v = B;`) or a temporary of the compiler
(kind 3, no definition link). The statements look alike; the optimizer treats them differently.

**55.1 Who makes the temporary.** `RdrQuestionOp` 10112720 reads `c ? A : B`. It is ONE select operation (0x552, no jump) when both arms are safe, the condition is a single compare and `MscIsQuestionable`
100ce380 agrees; else a branch, two stores into a new temporary, a jump over the second, a label at the end, and the temporary is the value (`RdrTopStackDst`
1014a330 comes here as well when `&&`, `||` or a compare is wanted as a value). An arm is unsafe (`RdrUnsafeQuestionArm` 101132f0, `RdrUnsafeQuestionArm1` 101133e0, `MscUnsafeQuestionArmLeaf` 10113340) when
statements hang on it, when it holds an assignment, a division or a remainder, a volatile operand, or a load through a pointer that is not marked as harmless. `MscIsQuestionable` says no for struct classes
and vectors up to 16 bytes, and otherwise only when an absolute value or one of the three jump-free patterns (`QuesNoJumpsNeeded` 10045050: sbb, setcc, cmov)
can write it (its reasons "equal arms" and `x == 0 ? 0 : x` do not count here, they pass by the last question; exact conditions: 66.4). A `new` expression is the same thing: pointer tested, constructor and pointer on one way, 0 on the other. Structs of other sizes than 1, 2, 4, 8 bytes get a symbol of kind 4.

**55.2 What it changes.**
- `GoptReverseCopyProp` 1015dd70 (gopt.md 3.2): `x = t` behind the end label disappears, the arms write x. Only for the temporary. A variable of the source keeps its copy `x = v`.
- `GoptCanCopyValue` 1010f280, lines 83-206: a temporary may stand in for another temporary, or for an automatic variable WITHOUT A NAME (a parameter or variable the expansion of a call made) that nothing aliases; anywhere else its readers keep reading the copy.
  A variable of the source is propagated freely.
- `UseCallDst` 10197c30: the result of an expanded call that goes into a temporary gets a `t = 0` in front of the body.
So when a list or a text built from the bytes writes the temporary as a variable, one copy too many stays (or one too few), and with it another register, another order, another tail.

**55.3 How it was found.** `rcfork 0x140303dc0 --lists opt` and `0x1428f5200`: first lists equal, first difference behind `GoptReverseCopyProp`; in both the true source had a temporary there (a `new` expression, a `?:`).
Inverse in the printer: a diamond whose two stores go to a kind-3 symbol is written as `c ? A : B`, statements of an arm in front of its value with commas.

## 56. Loops, `break` and joined tests in the first list: what moves, and the way back (read and inverted 2026-12-24)

The first list (`GlobalOptimize:enter`) no longer has the block order of the source. Three passes in front of it move blocks: the order walk `FgDFOReorderLoopRecogEx` 10107f20 (22.3), then per loop,
inner loops first, `LgRemoveBreakBlocks1` 1004a6b0 and `LgZtripTest1` 100496c0. All jumps they add are 0x103 (0x547 = 0x103 + 0x444 in managed code only, `FgMakeGoto` 10048440), so a 0x103 is never
written in the source. The printer has to undo the passes in reverse order: rotation, then break blocks, then the walk.

**56.1 `LgRemoveBreakBlocks1`: foreign blocks leave the loop.** Per loop, from its first block to its tail in list order:

| condition | what happens |
|---|---|
| loop flagged 4, or the block has no arc in or out | nothing |
| the block belongs to the loop or to one inside it (parent chain, `LgIsParentLoop` 1004ab50) | stays |
| else: a run starts, up to the last block in front of one that belongs to the loop | the whole run moves behind the tail, in front of the first block there that lies outside the loop and has a higher number in the order walk; runs therefore keep their old order, and stand in front of everything that followed the loop |
| the loop has inner loops and own blocks behind its tail | first the tail block moves behind the last of them (split-off code 102a6bc8) |

Every cut (`FgMoveBlock` 1004b190) asks `FgBreakFallThrough` 101070e0 for a jump to the old follower when the block fell into it. Is the block in a loop, the old follower outside of it and the block's
last instruction a two-way test, `LgInvertBreak` 101a92e0 turns the test round (`FgJumpInvert` 10048620: relation inverted, the two targets exchanged). That gives four traces:

| source | in the first list |
|---|---|
| `if (X) { S; break; }` inside the loop | the test jumps out to a block behind the loop's last jump: `if(X) B; .. goto top; B: S; goto out` |
| `if (X) break;` | the run holds only the jump `goto out`; its emptied block goes, the test jumps to `out` itself |
| the loop's last block fell out of the loop (test at the bottom) | the tail is turned round as well and gets its own jump back 0x103: the last test stays apart from the jump |
| `if (X) return E;` in a loop | as the first row, the run ends in the return |

**56.2 `LgZtripTest1`: the test at the top gets a copy at the bottom.** Only when loops are optimized (TLS +0xdcf4), and only when all of this holds:

| condition (in the order of the code) | routine |
|---|---|
| the loop's first block holds no operation 0x583 | 100496c0 |
| its tail ends in a plain jump to the first block | 100496c0 |
| the first block ends in a two-way test whose target lies directly in the parent loop, or the loop has no parent. An exit that leaves two loops at once is not rotated | `LgHasZtripTest` 1004a810 |
| the tail holds more than its jump; or it is only a jump and somewhere between first block and tail stands a real statement, unless the block in front of the tail ends in a test that leaves the loop | `LgUsefulZtripTest` 10102a90 |
| the first block has no intrinsic 0xde and no group 0x555 | `LgDontDupLoopTest` 100483b0 |
| nothing stands between the compare and its branch, or the exit is not itself the body of a loop. What stands there is copied to both exits | 100496c0 |

Two consequences for reading: `while (X);` with an empty body is not rotated but turned into a loop on its own test (first block = tail, test inverted); and `for (; A;) { ..; if (B) break; }`, whose
bottom test already leaves the loop, keeps both tests where they are. A loop that is rotated has its test twice, the second one inverted, marked 0x80 at +0xd, with a jump 0x103 to the exit behind it.

**56.3 The walk and joined tests.** In `if (x || (s, !z)) S else REST` the walk puts REST first and S behind a jump 0x103. Statements that stand between two tests with the same target belong to the second
test: `a || (s, b)`. They are written so only where the whole `if` / `else` is printed; between two separate `if`s they are statements.

**56.4 The way back in the printer (`rcil2c`):** `unrotate` (56.2), `breaks` with `stretch` (56.1), `shortcut` and the join in `block` (56.3), `loop` / `bottoms` (a `do` .. `while` only for a jump back
that the compiler did not make). A run behind the loop's last jump goes back in front of the block that its test fell into. Two conditions keep that right: the jump back must be the LAST one to that
label (an inner jump back is a `continue`), and the run must be entered only from inside the loop.
- Round trip of the 417 known functions, first list equal / same code: 330 / 328 before, 337 / 332 after, none lost. 8,000 first texts from bytes: 5,481 -> 5,482 exact, 20 with fewer differing rows, 0 with more.
- `bin/rc flowitems ADDR` prints the items of a function as read, after `breaks` and after the joins.
- Open: functions that still need a `goto`: 0x14159eef0, 0x140bdef50, 0x141e0b2a0, 0x142973980, 0x142370cf0, 0x141cf34e0, 0x140e90bf0 (switch inside a loop, two exits into one block, scopes with destructors).
  The move of the tail behind the last own block (last row of the first table) has not been seen in a known function and is not inverted.

## 57. Marks at the entry of a scope, and the protected copies of /GS (read and inverted 2026-12-24)

**57.1 Scope marks.** `ItfRemoveScopes` 100cc6d0 replaces the scope tuples 0x598 / 0x599 by block lists and puts an operation 0x577 with bit 1 at +0x3c ("this object is dead here") at the entry of the scope
for each local that `StkIsScopeSensitiveLocal` 100cc8f0 names: address taken, automatic, larger than 16 bytes. `MscRemoveAcyclicScopeEntryKills` 100822e0 runs directly behind the loop graph is built
(`dop2_InitialOptsAndSetup` 100961b0) and removes every mark whose block lies in no loop. So a mark that is still there says two things about the source: the object is declared inside a loop, and its scope opens
at this statement. Inverse (`rcil2c`, `statement` and `scoped`): the block opens at the mark, and the object is declared there. 24.3 has the pass, but not the order of the two routines.
- Nine known functions lost differing rows: 0x1421b9580 132 -> 48, 0x14159eef0 437 -> 354, 0x141e9fa00 393 -> 337, 0x141e0b2a0 114 -> 77, 0x142370cf0 613 -> 577, 0x141f818f0 686 -> 648, 0x1410cdf70 493 -> 461,
  0x141e8ab40 266 -> 235, 0x141e76000 280 -> 275. The marks stand only in true lists; the machine code shows them at most as a frame slot that is shared.

**57.2 Protected copies.** `GSShadowPtrParams` 100967f0 gives some parameters a second home among the protected locals (`GSMakeProtectedCopy` 1016e610): `copy = parameter` at the entry, then 0x577 with bit 2
on the parameter, and every use goes over to the copy (`GSReplaceVulnerableAppearances` 10051840). The copy is not in the source. All of this must hold:

| condition | routine |
|---|---|
| optimized, /GS on, not managed, no variable argument list for the last parameter | 100967f0 |
| one local variable is a buffer: its type is marked by the front end and it is larger than 4 bytes (any size with the strict pragma) | `GSIsPtrParamCandidateFunction` 1019efa0, `GSBufferCandidate` 1005f210 |
| the parameter is a pointer, or is used as one | `GSIsPtr` 10051120 |
| its value, or one computed from it (each parameter has the set of symbols its value flows into), is the address of a STORE (0x510, 0x525), an argument of a call, the function called, or an operand of an intrinsic that reads or writes memory. Reading through the pointer is not enough | `GSMarkParamCands` 100511e0, `GSPropagateVulnerable` 10053200 |
| no copy for an argument handed on to a function of the same file that is known to treat that parameter safely | 100511e0 |
| plain data passed by value (symbol flag 0x40000000): copied as soon as it is used at all, when its type is marked as a buffer or a part of it is used as a pointer; other classes passed by value never | 100511e0 (end), `GSPODParamHasPtrMember` 101b0bf0 |

The front end marks a class as a buffer (`Symbol_t::HasStringBuffer` in c1xx.dll) when it has an array member whose elements are no pointers (`DefineMember` 10081600), a member or a base that is marked
(10081600, `AddBaseClassToCurrentTag` 10072c80), or when it is plain data of more than 8 bytes without a pointer in it (`EndCSUDefinition` 100c7b10, `CheckForEnhancedGSPOD`).

Inverse (`rcil2c.unshadowed`, before anything else is read): the copy becomes the parameter again and its two rows are dropped.
- 57.1 and 57.2 together: first list equal 337 (as before), same code 332 -> 334 of 417, none lost.
- A by-value class parameter WITHOUT a copy in a function where the others got one has a class with a constructor of its own: the last part of `GSMarkParamCands` 100511e0 copies only plain data by value (front-end flag
  0x40000000). Probe: `struct {s8}`, `struct {void*}`, `struct {s8[1]}` copied, a class with a constructor not. The printer gives such a parameter's type a constructor (`guarded` in `rcil2c.unshadowed`): 0x142370cf0 577 -> 470 rows,
  no other of the 417 texts changes.
- Open: a parameter only used as a whole is declared `B8` / `B24`; these are arrays, so they count as buffers.

## 58. Leaving a scope with destructors: marks, copies, and one shared copy for returns (read 2026-12-24)

**58.1 Who writes the destructor calls.** The front end does not. It keeps a stack of states and hands over three marks: 0x579 behind a constructor (holds the destructor call), 0x57a when the state ends, and
0x57b at every way out of the scope: closing brace, `break`, `continue`, `return` (`CFlow_Break` 100b4d70, `CFlow_ExitReturn` 100cd900, `CFlow_ExitBlock` 100cd820, `unwind` 100cdac0 in c1xx.dll). A `goto` to
a label that comes later goes to a private label first; that piece (0x57b, `goto L`) is put directly in front of L, and the straight way jumps over it (`CFlow_Goto` 10134c80, `CFlow_Label` 10134d70).
The back end replaces each 0x57b by a COPY of the destructor calls of all states that end there, the newest object first (`CxxEH_canons` 1007c7d0, `canon_OPDTORACTION` 100bc630). So each exit has its own copy, and
each copy is expanded by the inliner on its own.

**58.2 `FgCppDestructorMerge` 10166760: the returns share a copy.** It runs behind 58.1 and in front of the inliner, for the whole function:

| condition | routine |
|---|---|
| not when the function flags +0xe4 have a bit of 0x4800000 (meaning not verified) | 10166760 |
| only jumps to the exit label of the function, so only `return`; `break`, `continue` and `goto` keep their copies | 10166760 |
| with a returned value: it must lie in an automatic variable WITHOUT a name, the front end's temporary (`return E` in such a scope always saves E first); a return that hands over a named variable or a constant is left out | 10166760 |
| the destructor group stands between the marks 0x5a7 and 0x5a8; one group without its first mark ends the pass | `AddDestructorGroup` 10166ba0 |
| only calls with the object's address as the single argument, or the array form with four | `MatchDestructor` 10166c10 |
| two groups are alike from the END: same destructor, same object, counted backwards | `CompareDestructors` 10167260 |

For each group, in the order of the jumps to the exit, the later group with the longest common end is taken (of equal ones the first). `MergePath` 10167070 puts in front of the common part of the earlier
way `result of the later way = own result; goto common part`, both with line number 0; what stood behind is dead.

**58.3 What it looks like.** `{ O a(n); if (c) return 5; g(); return h(); }` gives in the first list `t3 = 5; t4 = t3; goto L; .. t4 = h(); L: ~a; return t4`. In machine code this is a variable set on several ways,
followed by the clean-up code and one exit. The same code can come from a result variable in the source; the temporaries have no name (24.1, 55.2), a variable has one.
Inverse, not built: statements in front of the only `return t` that each touch one local object, with `t` a temporary set on several ways, are destructors; the ways that set `t` are returns.
- In the known functions: 2 of 417 (0x142973980 with three merged ways, 0x1410cdf70 without a value). `bin/rc atpoint FILE FUNCTION ROUTINE:enter ..` prints the list at any routine before the optimizer.

## 59. A text the compiler changes again is the wrong text (2026-12-24)

**59.1 The principle.** The lifted list is what stood behind the optimizer. Printed as C++ and compiled again it must come back unchanged. Where it does not, a fold of the compiler acted on our text that did not act on the original,
so the original was written in a form this fold cannot reach. That is a question to ONE routine: under which condition does the fold not act?
`bin/rc selfrt N SEED NAME` makes both lists for random functions, no known source needed; `runs/low/main/selfcen.py` counts what differs, separately for functions with and without a row left.

**59.2 A constant under a mask of low bits.** `OptPushCstMask` 1016fa40 (called for every `&` with a constant, OptPeeps 100aca70 lines 473-497) hands the mask M down through sums, differences, products, shifts by constants and
`& | ^`, through the narrowing conversion (0x515) but not through a widening one (0x514). For a sum the bits up to the highest bit of M count. A constant c it meets becomes `c & M`, or `c | ~M` when `M & ~c` is
the smaller number: `(x + 511) & 511` ends as `dec; and`.
So `add r,511; and r,511` says that no `&` stood over the sum when the masks were handed down. A variable for the sum does not help (GoptSingleUseCopyProp puts it back into one tree), nor does a mask of 64 bits, `% 512`, a shift
to and fro, a bit field. Of 13 forms compiled one keeps the constant: `v ^ (v & ~511)` with v the sum. v has two readers there, so GoptSingleUseCopyProp 1010c770 leaves it alone; then the common operand v is pulled out of the
exclusive or (`Factoring` 100ae870, FactVar with 0x531, then OptPeeps once more), the operand of the new `& 511` is the leaf v, and the push stops at it. At the end of the optimizer the sum and the `&` are two statements.
- In the reader: `masked` in `rcun.cs` (option `mask`), for a constant the push would have changed. 24,000 functions (seed 5): 55 texts change, 14 become exact, 41 lose rows, none gets worse. In the bytes of 40,000 functions
  147 have such a pair, 115 of the 168 places with c = M.

## 60. A struct handed over by value in a register lives in its home cell (2026-12-24, read, recorded, 60 probes)

Routines: `ComputeAddressTaken` 1010be60, `LoAllocFormalArgReg` 10064e40 (called by `LoProcessFormalParams` 100645c0), `LoCheckCallRetToJmp` 1016cfe0.

- `ComputeAddressTaken` walks the parameter list that hangs on the entry tuple (kind 0x17). Every parameter whose type class is 6 or 7 (struct, class, union) gets the mark "address taken", whatever the function does with it and
  whatever its size (1, 2, 4 or 8 bytes; larger ones are passed by address). A marked symbol is no register candidate. Locals of the same type get no mark: `F t; t.b = x; g(t);` compiles like a plain number.
- Consequences in the bytes: the register is stored in the home cell `[rsp + 8 + 8i]` in front of the prologue, at the width of the struct; every use behind a call reads the cell again (in front of the first call the value
  still comes out of the register); a changed member is stored back although nobody reads it (`bts r,10; mov [cell], r`); the function has no tail call. Members of 4 + 4 bytes are read from the cell each on its own or by a shift.
- What does NOT look like this: a scalar converted to a struct inside the function (register, tail call), a volatile scalar (cell, but the tail call is there), a struct copied into a local at once (callee-saved register).
- *Inverse* (`rclow.bycell`, option `bycell`; `rcvar.byvalue`): the parameter is stored in front of the prologue, its address is not taken by the code, its cell is read, and a callee-saved register is still free: a scalar
  would have got that register (NColor spills only when none is left). The parameter gets a struct type of the width of the store, both its register copy and its cell are the variable itself. When no register is free it is mostly
  a real spill (61 of 77 functions): then the struct is only the second reading of the search (`bycell` = 1).
  8,000 first texts: 56 changed, 17 exact instead of 2, 2 worse (a variable argument list, a cleanup fragment), none lost.
- Not covered: a function with a variable argument list stores all four registers as well (0x142136430).

## 61. A function that calls itself has four callee-saved registers (2026-12-24, read, probe with twins)

- `Lower` 10144c70, last loop over the list: every call that is left sets "function has calls" (function +0xe4 bit 0x4000). When its target, direct or through a known function pointer, is the function being compiled, it also sets
  function +0xe8 bit 0x1000. That is the only place that sets this bit. A tail recursion that became a loop is gone by then and does not count.
- `NColMdPerFuncInit` 100925b0 is the only reader: with the bit set it takes the "extended" registers out of the usable set (`NColMdInitialize` 100fc340 fills that set with r12, r13, r14, r15 in all four widths). What is left are
  rbx, rbp, rsi, rdi; the fifth value that lives over a call is spilled.
- Probe: the same tree walk calling itself and calling another function: rbx, rdi, rsi, rbp and two home cells against rbx, rdi, rsi, rbp, r14, r15.
- *Inverse*: `rclow.selfcall` lowers the number of registers that `bycell` expects from 8 to 4. The other way round: r12 to r15 in use means that no call of the function names the function itself. A self-call must be printed as
  one (`rt_fn`), also when a parameter is a struct (`rcil2c` hands the struct on by name).

## 62. Base and index of an address made of a variable and a loaded pointer (2026-12-24, read, recorded, 31 probes)

- `OptFuncExpr` 100a74b0 (second run, behind GlobalOptimize) sorts the operands of a sum by weight (`OptLeftWeightTree` 100abf60, section 8): a load through `p + C` is a tree and goes in front of a plain variable, so
  `x + [p + C]` becomes `[p + C] + x`. Seen in the list on entry and return of the routine.
- `BuildAddr` 10062950 then makes the address. Its case "first operand in memory, second a register" exchanges the two again when the sum has a reader that is a copy (0x510), a return value (0x528), a compare (0x53d), or an
  argument (0x50d) that is the sum itself. A reader of any other kind, above all an argument that is read THROUGH the sum, leaves the memory operand as base. Two registers are never exchanged here.
- So for an element `p->a[i]` in a loop, where the strength reduction made `x = i * 8`, three sources give three codes:
  `use(p->a[i], ..)`: `mov rcx,[p+C]; mov rcx,[rcx+x]`; `c = p->a[i]; use(c, ..)` and every inlined accessor: `mov rax,[p+C]; mov rcx,[x+rax]`; `q = p->a; use(q[i], ..)`: `mov rcx,[p+C]; mov rcx,[x+rcx]`.
- *Inverse* (`rcvar.indexed`, option `idxv`): the lifted text says one, the order of base and index the other: the value gets a variable of its own, or the pointer does when the load overwrites the pointer's register.
- With the value in a variable the call has nothing in front of it that keeps it in place: `w = f(c); i++; x += 8; v = w` would sink to the last line (`GoptSingleUseCopyProp` 1010c770). The machine code has the call first,
  so the result went into `v` at the call and the late `mov v, eax` is only the scheduler's order. *Inverse* (`rcvar.callto`, option `callto`).
  8,000 first texts: `idxv` 27 changed, 13 exact instead of 1, none worse; `callto` 29 changed, 16 exact instead of 5, 1 worse.

## 63. A frame cell written by one register class and read by the other (`GrgIdentifyCandidates` 100de7e0, axis `pun`)

The allocator looks at each operand of a local by itself: a local whose accesses are of both classes (general and float) is no register candidate and stays in memory, each access with
the type of its instruction. So a cell of the frame that is stored by a float instruction and read by a general one (or the reverse), or a float cell stored and read back in one block without a call,
was a local read through another type (a union, `*(int*)&f`). Inverse: `puns()` (rclow.b.cs) gives such a variable an own frame object at `PUN + 16 * number`, every store and read typed by its
instruction. Left out: cells of outgoing stack arguments (an operand counts only when the reading instruction has the memory operand itself). `_mm_set_ss(m[cell])` is written `_mm_load_ss(&cell)`.
Measured (8,000 first texts, seed 31): 24 changed, 1 exact, 12 closer, 2 further away, none lost. Not verified by a probe for each branch: 8-byte cells with halves of both classes.

## 64. Unrolled and vectorized loops (`LurUnroll` 100866b0, `Vectorize` 101637f0, axis `unr`)

**What the compiler does.** `LurDetermineDoUnrollAmount` 10086ac0 with `LurCountTuples`: a loop is counted (instructions n, blocks, loads, stores, float instructions, products of two variables,
divisions, float compares). No unrolling with stores but no loads, or n > 24 (128 with floats). As many loads as stores and no float: only for a KNOWN count above 24 (factor 2, or 3 when the count is at least
1000 and divisible by 3). Otherwise, below 16 blocks: known count: the largest divisor from 10 (floats without a float compare) or 6 down to 2; only floats, no memory, n < 85: 8; unknown count: 4.
Two loops come out: a guard `n >= 4`, the main loop with 4 copies (count `((n - 4) >> 2) + 1`), then the rest test `i < n` and the rest loop, which is the loop of the source. A vectorized loop has the
guards `n > 0`, `n >= 4` or `8` and, for two arrays, "do not overlap"; its rest loop is unrolled in turn when it has floats.

**Consequences for the source.** An unrolled loop of unknown length that only copies has FLOAT copies (4 bytes through a general register are what `f = g` becomes). A vectorized loop has no variable for the address of
an element: `T* p = &a[i]; *p = *p + ..` and a reference are refused (`VECT_LoopIsGoodCandidate` 10163320; probe), `a[i] += ..` and `a[i] = a[i] + ..` are taken.

**Inverse.** `Fn.unroll()` (rcfn.cs), on the blocks before anything is lifted: the first guard goes to the rest test always, what only the guards led to falls away (no call or return in it, entered at the guard only,
a compare with 2..64 and `<` among the guards, a loop inside). Tests in front that the rest test asks again (`n > 0`; the rest test of a vectorized loop whose rest was unrolled) are dropped by the lifter (`asked()`),
after the return value was decided. A rest test on two extended registers compares the 4-byte halves (LurHoistConverts 10049d40). `rest()` (rclow.rest.cs) then brings the rest loop into its form: down counter ->
`i < n`; pointer biased by a constant -> the pointer itself, `lea v,[p - C]` in the loop -> a variable `v = p`; f4 copies; a limit read by `movzx` from a byte or word is signed when the test is.
Is the pointer of the rest loop taken from a pointer that went on through the main loop, the source steps a pointer; is it made anew from the index (`lea r,[a + i*..]`), the source has `a[i]` (loopix `p` / `i`).

**Which address the stepped pointer sits on (`nested()`).** `LoptStrengthReduce` 1015e900 works in rounds. `LoptFindCandidates` 1010e7f0 pushes the sums `pointer + constant` in block order, `LoptGetCandidate` pops them, so the
starts are appended to the landing pad from the last to the first. An address of an address (`q = p + X`, then `q + m`) is found one round later, its start stands behind the others.
`LoptCombineInductionVariables` 1015f1c0 begins at the end of the landing pad; with equal uses the next start absorbs the one in hand and keeps all. So the SECOND address found in the LAST round stays:
all members read through one pointer: the second member address (`+8` for floats); a nested object at X with its own copy constructor: X + its third member. The constant C in the bytes therefore says
where the first nested object begins: two member addresses before C. Probe with ten layouts: `runs/low/main/unr/bias.cpp`. A nested object with only two members: not verified in the code (it should give the first member address).

Measured: the five functions of the sample pool with an unrolled copy loop are exact in the first text (before: 6 rows each, or not at all in this form); probes `unr/own.cpp`: plain, unrolled, scale (314 bytes, vectorized),
add (vectorized) exact in the first text, sum exact with the right /fp flag. Open: factor 2 (`isum`: the rest is a single round, the sums are split), constant counts (k copies without a loop), loops completely unrolled.

## 65. Expression trees: bit assignments, masked values, one-byte results, ranges, bit tests, block copies (read and checked 2026-12-24)

Options of the reader: `rmwk`, `msk`, `ret4`, `nar`, `range`, `btv`, `mcpy`, `and8` (all on, `=0` switches one off). Files: `rclow.cs`, `rclow.b.cs`, `rclow.c.cs`, `rcsig.cs`. The counts come from one scan of
59,838 functions (seed 7, holdout samples left out): how many texts an option changes, how many of these are exact with / without it, sum of differing rows with / without it.

**65.1 A bit assignment is cut in two, or not (`rmwk`).** `OpeqBitAssigns` 1009a970 runs once, behind the global optimizer. It looks at every plain assignment (0x510) to a place read through an address whose tuple directly in
front is an OR, and hands it to `OpeqTryBitAssignRewrite` 101a45b0. That routine writes `[m] = [m] & K; [m] = [m] | v`, two instructions on memory, when all of this holds:
- the OR's result is the stored value and a compiler temporary; the place is a plain memory leaf; the base of its address is no expression tree of its own;
- `OpeqSearchForAndOfOpr` 101a4720 finds under the OR an AND whose FIRST operand is the same memory leaf and whose second is a constant (it walks into operands that are expressions, not into variables);
- after the tree has been put into its canonical form the top is still an OR;
- no source of any instruction from the one `SduTreeTop` 1005fd90 hands back up to the store may be the same place (`ItfPartialInterf` 100ddb70), the AND itself excepted. `SduTreeTop` steps back once more behind the
  last operand, so the instruction directly IN FRONT of the expression is asked too.

  In the bytes: `and [m],K; or [m],v` when cut, one load, `and`, `or`, one store when not. In front of the assignment `v = [x]`, `[y] = [x]`, a call whose result nobody takes, an address read in the same expression
  (`F((*a)[2])`) keep it whole. A value that was worked out (`*b + 1`, a cast, a compare), the result of a call, a store of a constant, a label or branch, and an address sum made here for the first time let it be cut.
  A value a test has read before is a register: there is no memory operand, nothing is cut.
  "The constant C lies inside the mask K" is no sign of anything: `OptPushCstMask` 1016fa40 ORs the constant of a field assignment into the mask.
  *Inverse* (`rmws` with `own` and `cut`): a store whose value was loaded for this statement alone, with both constants, C inside K, at a place where the plain assignment WOULD have been cut: the source set bits first and
  cleared others behind it (`m |= C; m &= K`: at that point the last operation is the AND, so nothing is cut). Everywhere else the plain assignment is right.
  Probes: 4 files, 87 functions, what stands in front in each form. 12 functions, exact 3 / 1, rows 123 / 198. The first version of the rule acted in 87 functions; in the 75 it no longer touches the plain text has the same
  number of exact functions (62) and 291 rows instead of 299.
  No inverse: `and [m],K; or [m],C` where a plain load in front of it in our text gives one load (15 functions).

**65.2 A masked value keeps a variable of its own (`msk`).** `and r,C; jcc` where nobody reads r again, although `if (x & C)` gives `test`. The variable v of `v = x & C; if (v)` disappears when `GoptSingleUseCopyProp` 1010c770
puts its value into the reader. For that:
- `GoptSingleUseCopyPropRebuildCandidateList` 1009b790: v is the target of an assignment; `GoptSingleUseCpropUse` 1010d710, `GoptSingleUseCpropDef` 101a7ba0: exactly one definition reaches the reader, the definition has
  exactly one reader, same storage and offset, no struct, nothing volatile, v does not live on behind the block;
- `GoptSingleUseCopyPropLegal` 1009b880: the reader is no choice (`?:`), and the value may move over everything between definition and reader and over the whole tree the reader stands in (`ItfMovableInRange` 100dd090).

  When it fails the compare is `test v,v`; `PpSsaTest` 1007ff90 drops that behind the operation that made v and brings the operation down in front of the jump. What is left is `and r,C; jcc`.
  *Inverse* (`unread`, `hold`): one of four sources, told apart by the frame and the flow. (1) Two definitions, the other one in a block whose test goes to one of the same two places (`if (g) v = E; else v = 0; if (v)`).
  (2) A second reader that went later (`v = v ? v : v`): the variable leaves a hole among the home cells of the register saves. (3) *New:* one definition, one reader, but a store or a call stands between the LOAD and the test:
  `v = [m] & C; [p] = x; if (v)`; the mask is written where the load stands (`early`). (4) An argument list with another call.
  Probe: 17 of 20 exact. 53 functions, exact 13 / 0, fewer rows 39, more 0, rows 1625 / 1774; form (3) 11 functions, 554 / 607.
  No inverse: a masked value read as a choice in an argument list that holds another call (3 functions).

**65.3 The 16-byte loop of a block copy (`mcpy`, new).** `CgiMemcpy` 10152e80 (memcpy and struct assignment are the same operation there) asks `CgiBestBlockIntrinExpansionMethod` 101533f0 for one of seven methods. For a
constant size, optimizing for speed: both addresses known to be aligned to 16 bytes: unrolled aligned moves (method 1); else size class 1 to 4: method 6, `CgiXmmLoopForBlockIntrin` 10154110. Size 0 or unknown is
class 5 (`CgiGcpuClassifyMemBlockType` 10153800) and goes on to the methods for a string instruction, a loop or a call.
- Method 6 up to 0x80 bytes: plain moves. Above that: a copy of the target address OR the source address, AND 15, jump if not 0 to the call of `memcpy`; a counter (size / 0x80); a loop with eight aligned loads and stores, both
  addresses go on by 0x80, `dec`, jump back; the rest of the size in moves of 16, then 8, 4, 2, 1 bytes; a jump over the call.
- When the target is a local nobody reads, the stores and loads go as dead and the loop stays with nothing but its counting.
- *Inverse* (`blockcopies`, before the lifting): AND with 15 of an OR of two 64-bit registers, `jne`, a loop of 16-byte moves only (or of none) with two steps of 0x80 and one `dec; jne`: the way through the loop is taken out,
  the call stays and is written as `memcpy(target, source, size)` with the size from its third argument. rax then holds the counter on one way, so a function whose rax comes from there returns nothing.
- Probe: memcpy and struct copies of 144 to 65,664 bytes, 11 of 13 exact. 31 functions, exact 11 / 0, fewer rows 26, more 5 (four of them one constructor template with two copies into locals nobody reads; why the rows grow was not traced), rows 1224 / 3064.
  Before, the `and r,15; jne` was read as a variable of 65.2: 36 of the 89 functions of that option.

**65.4 Width of an operation (`nar`, `and8`).** `OptPushShortConvert` 1004c6a0 takes a narrowing conversion that stands over an operation and gives it to the operands: +, -, *, &, |, ^, - (sign), ~ always; << only when the new
width is not 4 and the old one not 8; leaves and memory operands are read narrower. `SmdResizeWorthIt` 10142330 decides later which operation is done in fewer bytes than written. Asked with the new width:
- not when the first reader takes more bytes than that (a shift count excepted); 2 bytes to 1: yes; 8 bytes to 1: yes, every operation;
- 4 bytes to 1: a compare yes; an AND only when its reader is a compare with 0 or with a power of two that is not the mask itself; copies of constants other than 0; other operations no;
- 8 bytes to 4 or 2: only copies, +, -, *, &, |, ^ with a memory operand (or a register that holds a part of a larger value).
- *Inverse, `nar`* (`rets`): `and al,C` in front of every way out: 4-byte arithmetic would have stayed `and eax,C`, so the operation was written in 8 bytes: `(u1)((u8)x & 1ui64)`. 47 functions, exact 22 / 0, fewer rows 46,
  rows 128 / 195. The same bytes come from a bit field in a unit of 1 or 2 bytes and from an accessor of one byte; all of them give this code, the 8-byte text stands for all.
- *Inverse, `and8`* (new, `and8` in `rclow.c.cs`): `or rax,rcx; and eax,15`. The text `(s4)(a | b) & 15` gives `or eax,ecx`, so an 8-byte operation under a 4-byte AND with a constant below 2^31 belongs to an 8-byte AND.
  Written so under a widening (index), in a returned value and in a masked variable with its compare. Probe: 3 forms exact, 0 before. 4 functions change, rows 310 / 296.

**65.5 A choice between two constants needs a zero (`ret4`).** `QuesTrySetCCPattern` 10045940 takes two constants, or 0 and anything. For a result that is not 1 byte wide it writes `mov r,0` in front of the compare, then `setcc`
into the low byte, then: constants from -1 to 2: a table of short forms; one apart: the lower one is added; one of the two is 0: minus 1, AND with the other value; 2, 4 or 8 apart and at least 4 bytes wide: `lea` with a scale;
else minus 1, AND with the difference, plus the lower one. A result of 1 byte gets no zero.
- `LgoDeadCode` 1007bb90 / `LgoCanDeleteTup` 1007c0f0 take the zero out when no reader of it is left. With several ways to the exit every byte write of al is joined into the whole of rax, which reads the zero.
- *Inverse* (`ret4`): exactly one lifted `ret`, `setcc al`, and a zero in eax nobody reads: the result is wider than a byte (4 bytes written; 2, 4 and 8 give the same code). 12 functions, exact 5 / 0, fewer rows 12, rows 120 / 145.

**65.6 Two order tests of one value (`range`).** `GoptRangeCmpFold` 10155b40, not in a profile-instrumented build. First compare: integer, one operand a constant, its only reader a branch. The next instruction (no label in between) is
a compare of the same type with a constant and the same leaf, its only reader a branch to the SAME label, the leaf unchanged in between. One relation says below (or below-equal, constant + 1), the other above (or above-equal,
constant - 1), upper bound not below the lower one. Result: `t = leaf - low` in a temporary, one unsigned compare with `high - low`, branch "above" to that label.
- In the bytes: the leaf stays a variable, so the difference is made as an address: `lea r,[v - low]`, or `add r,-low` where v ends. A difference written in the source is a temporary: `sub r,low`.
- *Inverse* (`ranges`): `add` or `lea` with a negative constant, unsigned compare, `ja`: `v >= low && v <= high`. Equality tests with neighbouring constants (`BtCodeGen` 10043d60, cases of a switch) end in the same shape with
  `jbe` into the range; the jump's direction tells them apart. No sign: low 1 or 128, low below 0, values of 1 or 2 bytes, a value with other readers.
- 57 functions, exact 17 / 0, fewer rows 52, more 2 (registers), rows 1100 / 1218.

**65.7 One bit by a variable number (`btv`).** `PpGenBitTest` 10080fb0 makes `bt r,n; jb / jae` out of a compare with 0 whose only reader asks == or !=: the compared register is wider than 1 byte, set once, read once, by an AND without
a constant; one operand of the AND is the constant 1 shifted left (`PpIs1ShiftLeft` 1019f650: a shift of the AND's own width, the 1 set by a move), the other one a register or memory; the AND is at least as wide as the count.
- So `x & (1 << n)` gives `bt` and `(x >> n) & 1` stays `shr; test`. *Inverse* (`i_bt`): `bt r,r` of a value that is no constant: `x & (1 << n)`. 58 functions, exact 8 / 0, fewer rows 52, more 3 (registers), rows 1874 / 2158.

**65.8 `neg; sbb` (no option).** `QuesTrySBBPattern` 10045180 makes the pair for == and != of whole numbers only; the other relations are taken when the compare is unsigned, as `cmp; sbb`. The reader takes the pair as a
whole (`negof`, `carried`) before it reads the `neg` alone; an option for the single `neg` was reached by none of 59,838 functions and is gone.

**65.9 The target of a conditional move is read.** `cmovcc r,x` leaves r as it was when the condition is false. The search for the parameters of a function (`rcsig.live_in`) did not count that as a reading: `max(a, b)` lost a parameter.
Probe 7 of 9 exact, 2 before; one function of 59,838 changes.

First texts with all of this: `first 8000 31` 5,656 exact (5,655 before; one gained, none lost), `first 8000 4711` 5,598 (5,598).

### Not verified in the code
- That a `return` of a narrower value carries no conversion (65.4) rests on the list printed for one probe, the routine that builds the return was not read for it.
- The other sources of 65.4 (bit fields, accessors) rest on probes. The rule for `jbe` in 65.6: `BtCodeGenBasedOnMatch` 10043370 and `FgCrossJumpRemove` 100b58e0 were not read again.
- 65.2, sources (1) and (2): the order in which the home cell is given up (`StackPacking` 10091a70, `MdmUsesOneParamHomeLocation` 1008fc00) was read by the author of the rule, not again.
- 65.3: how the size reaches the third argument when it is no constant (class 5) was not followed.

## 66. The reader of the back end: from the expression stream to the first list, and the text that gives a list back (read and checked 2026-12-24)

`RdrGetTuples` 10129be0 takes the front end's trees as a postfix stream and works with a stack of values. Every entry holds the operations made so far (its list), a list that has to run before the statement (pre list) and one
that has to run after it (post list, `i++`). The printer (`rcil2c.cs`) has to write a text for which these routines make the same list again. Switches: environment `RC_GIVEN=0`, `RCPR_<form>=0`. Counts: 417 functions with a
known source, their true first list printed, compiled and compared; "lost" = equal lists (or equal code) lost when one form alone is switched off.

**66.1 Order of the lists.** `RdrTopStackMerge` 10176540 joins two operands: list of the left one, then of the right one; pre lists left, right; post lists right, left. `RdrAssign` 100a6be0 joins the other way round: the VALUE's
list comes first, then the list of the target's address; pre lists the same; post lists target, value. No inverse of its own: the lifter keeps the order of loads by variables.

**66.2 Which constants the reader takes out (`putin`, one rule in place of two).** `RdrBinaryOp` 10148f10 is asked for every operator and every compare, with a parameter that is 1 only for two rare stream operators (0x68, 0x8b).
In this order, with that parameter 0:
- the left operand is an integer constant and the operator is +, *, &, | or ^: the operands change places. Everywhere, also inside a subscript;
- the current node is the member access itself (0x27: object + offset), or any node above it, at any distance, is a subscript (0x28) of which it is in the SECOND operand: nothing below is done (native code; managed code does it);
- the right operand is a constant: `x + 0`, `x - 0`, `x ^ 0`, `x << 0`, `x >> 0`, `x | 0`, `x * 1`, `x / 1`, and `x & m` with all ones of the operand's type: the operation is left out. `x | m` with all ones: only the constant is left;
- `(x + c1) + c2`: the constants are added, repeatedly, for integers of every size and for pointers, when the type word (class, sign, size) of the outer sum equals that of the inner sum's first operand (`EquivType` 100cce90);
- `x * 0`, `x & 0`, `x % 1`, `x ^ all ones`, differences `(x - c1) - c2` and all float operations stay as they are.

  Two constants never arrive here: the front end works them out (`crush_bcons_worker` 100bd290 in c1xx.dll), also the sign and `~` of one constant.
  So a list that still holds one of these forms had no constant there when it was read. It was put in later, for a parameter of an expanded function (`SubstituteActualAddresses` 1008ba80).
  *Inverse*: `putin` says for each operand whether a plain constant would be exchanged, dropped, joined or worked out; such a one is written `kk<T, c>()`, a function that returns the constant. Inside a subscript the plain constant
  is right for the last three. The parameter form and a real subscript give the same list there: a choice, the subscript is written (`rdridx`).
  The two rules before took only 4-byte sums, compared the mask with -1 (an unsigned mask is held without sign extension, so it was missed), had `x * 0` and `x & 0` among the dropped ones and did not know `| all ones`.
  Probes: 68 + 39 functions, one per branch: same list 68 and 39 (47 and 31 without the rule), same bytes 67 of 67 and 34 of 34. Without the rule 17 lists are lost; against the two old rules 3 lists more, none lost.

**66.3 A subscript in the list.** `RdrOpIndex` 10176030 (native code) adds base and scaled index with `RdrBinaryOp` and marks the constant of the scale. The product itself comes from the front end: constant first (`4 * 5`) for a
constant subscript, `index * 4` for a variable one. *Inverse*: an index with something under it that `RdrBinaryOp` would have folded, and `size * constant`, are written as `[]`.

**66.4 `c ? A : B` (`rdrq`, `rdrsel`, option `ques`).** `RdrQuestionOp` 10112720. Completes 55.1; exact conditions for ONE select operation instead of a branch with two stores:
- the condition is one compare, not a pending `&&` / `||`; neither arm has a pre or post list; the result is not void;
- no arm is unsafe. `RdrUnsafeQuestionArm` 101132f0 / ..`Arm1` 101133e0: a store (0x510), a division, a remainder and everything that is no plain operation (call, intrinsic, another choice) is unsafe; of the rest every leaf is asked
  (`MscUnsafeQuestionArmLeaf` 10113340): constants are safe; a memory operand only without side effect and with the mark "harmless" (who sets it was not read); a register, a variable or an address unless it is volatile. (The answer "a struct is
  unsafe" belongs to managed code.);
- `MscIsQuestionable` 100ce380 with 0 for its parameter "equal arms count" (so 55.1's `equal arms` and `x == 0 ? 0 : x` are no reasons of their own here; they pass by the last question): an absolute value (`MscQuestionToAbs` 1018ed30:
  one arm is the negation of the compared value, compare with 0, relation not == or !=), else `QuesNoJumpsNeeded` 10045050: result of class 1 to 4 (no float, no struct); integers compared, or floats with a relation other than ==
  and !=; optimizing for speed: no arm is the result of an operation. After that the cheapest jump-free pattern is asked for its cost, but the cost never decides: a conditional move costs 2, and 2 for each constant (3 in one
  byte), limit 10; for size 3 and 4, limit 12.
- A struct of another size than 1, 2, 4, 8 bytes: the arms give addresses, the choice is made between pointers.

  Probe, 33 functions: a select for variables, constants, addresses, `x == 0 ? 0 : x`, equal arms, `x < y` of floats; a branch for a sum, a load, a call, a division, a conversion to another size, a comma with a call, a float result,
  floats compared with ==, `&&`, `||`, a volatile, `i++`. The same list for all 33.
  *Inverse* (`diamond`): two stores into one compiler temporary that is read once behind the label where they meet become `c ? A : B`. Without it the code of 9 functions is lost, and 2 lists are gained: the text for an expanded
  function that sets the temporary is no longer recognised there. In lists lifted from the bytes the kind of the variable is not known; the default is `if` / `else`, because with `?:` in its place (`ques`, 231 of 8,000 texts
  change) 59 are exact against 61. A branch that would have become a select as `?:` was an `if` (`rdrsel`; matters only with `ques`).

**66.5 `!` and the bit it leaves.** A condition lies on the stack with the relation under which the FALSE way is taken (`x < y` as >=) and with a bit, clear at first. A bare value is compared with 0 (`RdrGetCondCode` 1008c880).
- `!` (0x1a) inverts the relation and flips the bit; `!!` flips it back. On a pending `&&` / `||` it exchanges the two ways out.
- "Branch if false" (0x38, every `if`) and the left side of `&&` take both as they are. "Branch if true" (0x39, the test of a `do`) and the left side of `||` invert the relation and flip the bit (`RdrShortCircuit` 1008bca0).
- The choice (`RdrQuestionOp`) takes the inverse of the relation, so the written one, and the bit as it is.
- So a choice with the bit had an odd number of `!`, its relation is the inverse of the written one. At a branch it is the other way round: with the bit the relation is the written one, without it the inverse. Only float compares ask for
  the bit: it says on which side of an order test an unordered result falls (66.6).
- *Inverse* (`not`, no switch): a choice with the bit is written `!(a R b)` with the relation before the inversion, `!x` only for a compare with 0. Before, every choice between 1 and 0 with the bit was written `!x` (`!(x < 5)`
  became `!x`), and in all other choices the bit was lost. Branches were right. Probes: 18 of 18 lists (10 before), 33 of 33 (32), 28 of 28 with branches and loops. No list of the 417 has the form.

**66.6 Order of the operands of a float compare (option `fcmp`; replaces the sentence about values in 53 F3).** Two steps decide:
1. `QuesTrySetCCPattern` 10045940 and `QuesTryCMovPattern` 100468b0 hand every float relation to `LoCorrectRelativeCCForNanCompare` 10186360, WITHOUT asking for the float mode. For a relation as it was written `<` and `<=` are turned
   round, so the greater side stands first (`seta`, `setae`, `cmova`, `cmovae`); for an inverted one (`!`, or arms that change places, `c ? 0 : 1`) `>` and `>=` are turned round (`setb`, `setbe`, `cmovb`, `cmovbe`).
2. `LoCmp` 101860b0. /fp:precise: the same correction for jumps (bit of the branch), nothing else. /fp:fast: the operands are exchanged when the first one is read through a pointer, or is a literal and the second one is not read
   through a pointer; for jumps, `setcc` and `cmov` alike, not for `sbb` / `adc`. (One exception, `[p]` against the only 0.0 of a function with loops, needs a function flag that `OtlScanTuplist` 101df620 and `PtInlProcessInstr` 1017e860 set:
   both belong to profile-guided builds, a hook saw neither run in an ordinary one.)
- So under /fp:fast only a JUMP shows the relation as it was written. For a value or a conditional move `comiss a,b; setb` with two registers is `!(a >= b)` in both modes, never `a < b`; with two operands read through pointers it is the
  other way round under /fp:fast (`seta` is the inverted one); with one register and one memory operand the plain relation always works.
- *Inverse* (`upright` in `rclow.cs`): asks whether the plain relation can give these operands and this test, else the inverse relation is written with the arms exchanged, or `!(..)` for the `if` made of a `cmov`.
- Probe: 160 functions (4 relations, 4 pairs of operands, 10 surroundings). /fp:fast 126 -> 150 the same bytes, /fp:precise 152 -> 152; the 8 and 10 others fail in the test tool (it lays the code over a place that has callers): read from
  an image of their own all 161 functions (one was added to make the image) are exact in the precise mode.
- 237 of 60,000 game functions have a value or a conditional move behind such a compare: 17 texts change, exact 3 (1 before), fewer rows 8, more 0. The whole option in 8,000 functions: 29 texts, exact 6 with, 0 without.

**66.7 Temporaries of the front end (`rdrvec`).** c1xx gives every function type whose result is a plain class a mark (`FixUDTReturnTypes` 100c8da0); `FinishFunctionCallTree` 100d0ac0 then keeps the value of each such call in a temporary
of its own (`temp_tree` 100b4ce0) and reads it from there. Vectors are such classes, so every vector that an intrinsic or a function returns has one, and a named variable gets its value by a COPY of it. *Inverse*: a vector set straight
from a call or an intrinsic and read once is nested into its reader. Without it 5 lists are lost.

**66.8 Hoisted intrinsics (`rdrint`).** `RdrFunction` 1014a5a0 puts an intrinsic with a value in front of the statement, its value in a compiler temporary, when `MscHoistIntrinTuple` 1018f3c0 says so: numbers 0x73c to 0x741 never, 0x737 and
0x738 when their constant is not 0, the others by a table of the target; 0xde and 0xdf are excepted. *Inverse*: such a temporary read once is written inside its reader. No list needs it alone: `RC_NEST` covers the same cases.

**66.9 Struct values (`rdrref`).** `RdrAssign`: 4,096 bytes and more are a `memcpy`. A struct value that is read through an address is first copied into a temporary (0x525), one that is a plain variable is not; then comes the assignment.
*Inverse*: a copy of a plain variable into such a temporary: the variable was read through a reference (parameter of an expanded function). Without it 6 lists are lost.

**66.10 The value of a switch.** Stream operator 0x3b: always stored into a new compiler temporary, without any question. *Inverse*: that store is written into the `switch (..)` (in `nested`; a second rule for it, `rdrswi`, is taken out).

**66.11 Alignment of a parameter that became a variable.** The variable an expanded function's parameter turns into gets the alignment of the parameter's own symbol (`ActualsToFormals` 10060930): 8 bytes for everything up to 8 bytes, 16 for
a struct of 12; a local of the source has its own. *Inverse*: a variable with more alignment than its type asks for is declared with it (`aligned`, option `symal`). The second rule for scalars (`rdral`) is taken out: nothing changes.
Probe: 14 functions, alignment of every variable printed.

Numbers with all of this: round trip from the first list 371 equal lists (368 before), 349 with the same code (349), none lost; from the optimized list 280 / 306 (unchanged). `first 8000 31` 5,657 exact (5,655), `first 8000 4711` 5,598 (5,598);
one of the two gained functions comes from 66.6, none lost. On lists lifted from the bytes none of these forms changes a first text (8,000 functions with every
`RCPR_` form off; `putin` and `not` never act there): constants are plain, no choice carries the bit, and no variable is known to be a temporary of the compiler. 66.6 is the part that acts on them.

### Found and not repaired
- `bindings` in the printer reads the row BEHIND the definition of a parameter variable (the lists of the compiler count from 1). With the right row 12 lists and one code are lost, because more parameters are written as helper functions then,
  and the test for them counts a store that itself reads the variable as "overwritten before the reading". `ExamineInlinee` 100bb180 and `InstrKills` 100bb710 ask for the time before the reading. Both belong together (`RC_REASON`).
- A struct parameter of an expanded function comes back with a second copy (0x525 of 0x525) or as a variable that is copied once more (3 of 24 probe functions).

### Not verified in the code
- `RdrBinaryOp`: the special case that turns 0xba5 into 0xba6 is about managed code, by the names of the intrinsics: 0xba5 is `CORFIELDREF`, 0xba6 `CORFIELDADDR`. `RdrOpField` makes the first; when something is added to its result, the reader wants the address of the field and not its value. (Read in MSVC-2012-Decomp, not probed.)
- `MscUnsafeQuestionArmLeaf` puts locals and parameters of the source on the unsafe side under `/RTCu` (TLS 0xdce0, set from the function's pragma state). cl refuses `/RTC` together with `/O1` or `/O2`, so optimized code never takes that branch. A second one is for managed code. (Read in MSVC-2012-Decomp, not probed.)
- `RdrFunction` was read only where it hoists; its order of arguments, the post lists of arguments and the hidden address of a struct result rest on the first author's reading, and so do `RdrOpEqs`, `RdrReturn`, `RdrArgument`,
  `RdrOpField`, `RdrSetUnionAccess` and `RdrBitAssign`.
- That the scale constant comes first for a constant subscript rests on the printed lists, the routine of the front end that builds the product was not read for it.
- `RdrFinalCleanup` 100debc0, which runs over the finished list, was not read.

## 67. Assertions of the source are invisible readers and walls (`GoptSingleUseCopyProp` 1010c770, read in text and assembly, 30 probes; 2026-12-24)

The game was built with its assertions turned into assumptions, `__assume(condition)`. They leave no instruction, but they are in the list until the optimizer is done, and other passes see them.

**67.1 What they are in the list.** `RdrGetTuples` 10129be0 makes a tuple of kind 0x14 (the kind of all marks for exceptions, scopes and lifetimes), operation 0x58d, with the condition as a tree at +0x3c; `GoptCanonicalize` 10110030 hangs the
condition in front of it as ordinary statements and leaves the value as its source. `__assume(1)` stays as `0x58d <- #1`. `__noop` inside does not count as a condition that is known (the code behind the call becomes unreachable, `int 3`).
`GoptRemoveAssumes` 10155fc0 takes the tuples (0x58d, 0x58e) away; `GlobalOptimize` 1009c270 calls it at its end, behind `GdfRemoveAssertions` and in front of the last `GoptDeadStores`, which removes the condition.

**67.2 The wall.** `GoptSingleUseCopyProp` walks through a block and notes for every variable the pending definitions (list at symbol +0x5c, state at tuple +0x25: 0xa = read once so far, 0xb = refused). At every tuple of kind 0x14 except
0x58f (a profile probe, not in a normal build) and except 0x577 with bit 0 of +0x3c (scope marks of `ItfRemoveScopes` 100cc6d0), and at operation 0x548, ALL pending definitions of the block are refused, of all variables touched so far, unless the
definition was already read once and its value is a plain operand (assembly 1010caf9, 1010d0a1 to 1010d12d, 1010d4a6). The marks of the exception state are such tuples and walls too: 0x579 behind a constructor, 0x581 a change of state, 0x57d, 0x57e and 0x576 around `try` and `catch` (in the list with /EHsc for every object with a destructor and every `try`; corrected 2 January 2027, the note said 0x58f was the exception state). So:
- behind `v = expression;` an assertion anywhere further down in the same block keeps v a variable of its own, although it is read once, whether the reader stands in front of the assertion or behind it, and whatever the assertion is about;
- an assertion in front of the definition does nothing; a value that is itself a variable, constant or place in memory and was read before the assertion still moves.
This is the usual reason for "a second reader that went later" (28.2, 65.2 form 2): of 74 texts the search had made exact with `v = v ? v : v;`, 47 do not need the line, 24 of the other 27 are exact with `__assume(1);` in its place.

**67.3 What it changes in the machine code** (pairs with and without the wall, `runs/low/main/idx/wall1.cpp`): `T* d = a->data; assert; d[i]` gives `mov rax,[rcx]; movsxd rcx,edx; mov rcx,[rax+rcx*8]`, without it `mov rcx,[rcx];
movsxd rax,edx; mov rcx,[rcx+rax*8]`; `k = i * 7; assert; p[k]` gives `imul edx,7; movsxd rax,edx` against `movsxd rax,edx; imul rax,56`; `k = x & 8; assert; if (k)` gives `and eax,8; je` against `test`; `k = n + 127; assert; k & 127` keeps
`add r,127` against `dec r`; `k = a*3+5; f(); assert; g(k)` computes k in front of the call. `k = n - 1; assert; k + 1` and a copy of an element give the same code with and without.

**67.4 A ring index** (59.2, second way): `v = x + C; i = v % N; assert(i < N); &p->a[i]`. The sum needs a variable of its own too: the assertion about i refuses both. i is a variable when `AddrModes` 10062620 looks at `i + C2`, so the
addition is `lea r,[r+C2]`, base and result the same register, where an expression gives `add`. This is the natural source of the pairs of 59.2; `rcun.masked` marks them, `rcil2c.wrapped` writes
`T wr(S k) { T i = k % N; __assume(i < N); return i; }`. First texts of 8,000 functions: 3 more exact, 4 closer, none worse.

**67.5 Other passes that ask for the tuple.** `VNF_ShouldParseStatement` 1015f6d0: no vectorization of a loop with an assertion in it. `GdfInsertAssertion` 100bf0f0 and `GdfInsertAssertions` 100c0280 take the condition as a fact.
`ExamineInlinee` 100bb180 looks at the parameters inside the condition of an inline function. `CgExamineFunc` 10136640 (size of a function for the expansion) names it. Read only at the place where they ask for 0x58d.

**67.6 In the reader.** `rcread.WALL`, `wall`, `walls`: `__assume(1);` at the end of a straight stretch, of every stretch, behind one definition (`keep`) or behind a named part of an expression (`keepart`). As a blind rule for first texts it is
wrong (8,000 functions: 16 won, 81 lost), so it is an alternative of the search. No rule yet that tells from the bytes in which block an assertion stood.

## 68. The stack frame: alignment, home cells, values that go through memory (checked against the code 2026-12-24)

Adds to sections 9 (`StackPack`), 11, 29.1, 49 and 54. "Right / corrected" says what the check of the rule against the routine gave. Numbers: 8,000 random functions, seed 31, first text; "changed" = texts that differ
with the rule switched off, "exact" with / without the rule, "rows" = functions with fewer / more differing rows with the rule.

**68.1 Which alignment a frame object has.**
The frame offset is a multiple of the alignment in the symbol (+0x30 = log2 + 1). Who sets it:

| Maker of the object | Alignment |
|---|---|
| `getsym` 10123ee0, for every automatic the first list hands over with a name (the front end's own `$S1`, a reference bound to a temporary, too), unless the source wrote an alignment | `MdmSizeBasedAlignment` 10197f60: 64 bytes and more 16, 8 to 63 bytes 8, 2 to 7 bytes 4, never below the type's own |
| the same, alignment written in the source (`__declspec(align)` on the object, the struct or a member; `__m128` member) | as written, also when it is smaller than the table |
| `do_allotemp` 10116630, asked by `RdrGetTuples` 10129be0: nameless objects of the front end (`f(V3(a, b, c))`, a class returned by value) | the type's own, no table: a struct of three floats 4 |
| `newnametabwithname` 10122d40: objects of the back end, among them the place for a plain struct a call returns | the size, at most 8; a caller may hand in another one |
| `MdmTransformArgs` 100dfda0, for each call: an argument of a struct type with more than 8 bytes, or a size that is no power of two | a temporary of the back end with at least 16, marked "written"; the argument becomes its address |
| `ActualsToFormals` 10060930: parameter of an expanded function | that of the parameter's slot: 8 also for a number of 1 to 4 bytes |
| `LoIsXmmMbMove` 100464e0: 16 bytes copied from one whole own object to another while optimizing | both are raised to 16, unless one carries another written alignment |

Probes: al1 to al7 (records of the symbols at `GlobalOptimize`, and of the makers).

**Inverse 1** (option `altab`, `rcframe.fit`; right, as an order): cutting the local area into objects, a layout in which an object has less than the size table gives comes behind those without one, because only the third,
fourth and "written" makers give less. No proof: the other layouts stay as alternatives. Any weight from 2 to 4 gives the same first texts. Changed 316, exact 100 / 98, rows 21 / 3.
**Inverse 2** (`decal` and, **new**, `decup`, in `Lift.partition`): when a chosen layout has an object off its table alignment, the declaration says so with `__declspec(align(n))`: smaller always, larger only where a hole in front of the
object proves it. Changed 7 (seed 31) and 13 (seed 4711), rows 2 / 0 and 5 / 1. In the layouts chosen first no object has less than the table (0 of 8,000).
**What the size of an object can be.** The size of a type is a multiple of its alignment, and a member of 8 bytes gives the type 8. Two conditions of `rcframe.fit` follow, both **new**:
- (`mult8`) an object with a cell of 8 bytes has a size that is a multiple of 8. The fit had laid out sizes like 28 that the printed type cannot have (its `sizeof` is 32), so the order it had checked was not the one that was compiled. Changed 18
  and 15, exact 2 / 2 and 4 / 2, rows 4 / 1 in both; the largest step from 59 to 17 rows.
- (`almore`) an object with more alignment than the table gives, whose size is no multiple of it, is no declared variable. Left are the parameter of an expanded function (1 to 4 bytes in a slot of 8) and the temporary of `MdmTransformArgs`, which
  the function itself never reads. Otherwise the hole means that the object in front is larger than what is touched of it. Changed 3 and 2, rows 2 / 0 and 0 / 0. Probe ap2.

**68.2 Whose home cell a local may take.**
`ColorStackElements` 100e1b40 offers the homes of the parameters to every object in list order (section 9): size ascending, inside a size by references. The first home that fits wins. Conditions:

| Question | Routine | Branch | In the bytes |
|---|---|---|---|
| does the home take anything at all? | `MdmFlagUnsafeForStackPackParams` 10072750, behind Inline, before anything folds | the parameter must be a plain source operand of some instruction in a block that dominates the last one; tuples 0x50d / 0x524 (argument) do not count | an object in the home of p: p is read on every way |
| what is a plain source? | `Tuple::AppendSrc` 100bebc0, `Tuple::AppendDst` 100bfc70, `AppendSrcMemRefRegs` 10141aa0 | base and index register of EVERY memory operand, read or written, stand in the tuple's own source chain | `x = *p`, `*p = 3`, `if (*p)`, `p->m`, a copy, a compare, a return, a switch, a widening count; `f(p)`, `f(*p)`, a narrowing or sign conversion inside an argument, a small struct handed on do not |
| dominates the last block? | flow graph of that moment | an early `return` whose condition folds later still counts as a way out; the body of `do .. while` is on every way, that of `for` / `while` not; a call that never returns has a way to the end, an endless loop has none | a local in the first cell BEHIND the homes although a plainly read parameter's home is empty: a way out was folded away (section 49, `fold0`) |
| does the object fit? | `ColorStackElements` | size at most the parameter's size rounded up to 4; offset fits the alignment; lives do not overlap | an object in the home of a parameter of 4 bytes or less has at most 4 bytes |
| may the object share? | `DetectCantPack` 10185320, behind Inline, before the flow graph | the ADDRESS of the object is an operand of a compare: it shares with nobody | an object in a home was never compared as `&obj` in the text |
| fewer than 4 parameters | `MdmAddDummyParams` 1008fb20 | made-up parameters fill up to 4; their homes are always open; none for a variadic function | objects in the cells behind the last parameter |

Order of the homes: they stand in the same list as the objects, so by the parameter's size, then by its own count of cell references, then by who reached the count first. A parameter that stays in a register has count 1; only
one that lives in its cell has more, and that cell is taken anyway. For free homes (size, position) is therefore the whole order.

**Inverse** (`src/rc/rclow.d.cs`):
- `rdplain`, **corrected**: `reads` now counts every access through the parameter; the first version left out `*(T*)p` at offset 0 because its probe read it inside an argument. About 130 probed forms agree. Against the first version: 107
  texts change, exact 52 / 52, no function with more or fewer rows. Against "no access counts": 442 changed, exact 203 / 203, rows 3 / 1.
- `homew`, right: an object known by its address only, in the home of a parameter of at most 4 bytes, has 4 bytes. Changed 24, exact 14 / 0, rows 24 / 0.
- `hsize`, right: of two objects in homes the one in the earlier home is smaller, or as large with at least as many references; what lies in a wide home while a narrow one in front of it is free has more than 4 bytes.
  Changed 16, exact 3 / 0, rows 16 / 0. Probe h1: a local does pass a free home when a parameter with more cell references offers its own first.
- `homelocal` (`src/rc/rcvar.cs`), **corrected**: a fifth or later parameter whose cell is loaded into a register and filled again with that value: from the store on the cell holds a local set from the parameter. The first version took cells
  of 8 bytes only and did not ask whether the home is open. Now: widths of 1, 2, 4 and 8 bytes, integer and float; the load, the only reading of the parameter, stands on every way; no open and empty home of a smaller parameter comes first (the
  home of a 1-byte parameter takes 4 bytes: hl1 y5); the address of the local may be taken in front of the store, which the scheduler moves, and then the store is written in front of it, because an object whose address is out is alive
  and cannot share the cell of a parameter that is still to be read (hl1 z1 lies in the home of the parameter, z2 does not). Where one of these fails only a volatile parameter gives the code: 0 of 16,000 functions, no inverse.
  Probe hl1, 29 functions: 25 exact; of the first 19 of them 18 exact, 10 with the first version, 5 without the rule. Game code: it acts in 8 of 16,000 functions, 7 exact as before,
  the eighth has 7 rows with and without it.
- `cmpa`, right: `p != &obj` with obj in a home: the address went through a variable, the reference parameter of an expanded `operator=`. Direct forms (pointer, integer cast, member address, order compare, value, inside a choice, either
  side) all keep the object out of the homes; through a variable, a reference, an expanded member or `p - &v` they do not (c1). Changed 3, exact 2 / 0.
- No inverse yet: all plain reads of a parameter stand in an arm of a condition that folds later, not only behind an early way out. The home is closed then as well. 57 of 8,000 functions pass over an open home (9 exact); giving the
  parameter a copy under `if (inline_true())` removed the frame rows of the four tried, none became exact.

**68.3 A value in a cell although registers are free.**
`NColProcessCandidateRegion` 10068680: a register candidate gets a register for every part of its life in which one is free; otherwise uses are folded, a better cover is tried, and `NColMakePhysregAvail` makes one free for one
instruction. It stays in its cell only where all that fails. What is a candidate is decided before, per operand, by `GrgIdentifyCandidates` 100de7e0: a named place whose address is not taken, not the target of a call, of a type
that fits a register (`TyMdCanEnReg` 100e0170: 1, 2, 4, 8 bytes, structs of these sizes too, 16 bytes of xmm).

Consequences: (1) a cell that is written and read in one width and one register class, while a register a call leaves alone is never named in the function, is no spill: it belongs to an object whose address is taken, or to a
volatile one. (2) Operands on the same bytes with another width, offset or register class are different candidates and meet in memory although registers are free: a union, a struct written whole and read by member, the bits
of a float read as an integer.

**Inverse** (`nospill`, `rcframe.cells` / `fit`), **corrected**: a layout that leaves such a cell alone as a variable costs more; the first version did not ask for one width and one class. Changed 52, exact 27 / 0, rows 52 / 0, the
same for both versions. Probes n1, n2.
(2) for the two register classes is inverted by the axis `pun` of section 63. Counted here with another tool: 18 of 8,000 functions (2 exact); two widths on one cell: 85 (16 exact), no inverse.

**68.4 Struct copies of 16 bytes through memory.**
`LoIsXmmMbMove` 100464e0, for exactly 16 bytes: both sides known to be aligned to 16 (an own object must carry "written"; a memory operand its +0x3c) = one aligned move; one side a vector temporary = one move, unaligned if the other side
is; else in size mode one unaligned move, in speed mode the block copy. There `CgiGcpuMemcpyBlkMovAlignedXMMUnrollWorthIt` 10153860 asks for the LARGER alignment of the two sides: 16 or more, and at least 1 and fewer than 10 pieces
(speed) or 4 (size) = pieces of 16 bytes, `movaps` on the aligned side, `movups` on the other. Otherwise pieces of the smaller alignment, at most 8, which end up in registers when the object's address is not taken.

**Inverse** (`x16`, right): 16 bytes of an own cell at a multiple of 16, only moved as a whole from and to memory, while a call-saved xmm register is free: a struct aligned to 16. It was handed by value to an expanded function
or declared so; the code is the same. Changed 5, exact 4 / 0. Probes cp16 to cp19.

**68.5 Constants stored next to each other.**
`RdrConstantVectorInitToIntrin` 1004f200 with `RdrConstantVectorInitHelper` 101a6760, asked by `dop2_PreLowerGlobalOpts` 1004ef00 for every assignment behind the global optimizer. Joined to one 16-byte store when all hold: the source is a
constant; the target is a named place whose object is aligned to 16 or more; the offset is a multiple of 16; the type is a SIGNED integer of 1, 2, 4, 8 bytes (pointers count as such) or a float; the next instructions assign
constants of the same type to the same object, each right behind the last one, until 16 bytes are full. A call of memset with 0 for the rest counts as the rest (`RdrRevertZeroInit` 101a6810). Any other tuple between ends the run.

**Inverse** (`vecu`, right, one of three): constants kept apart although they fill 16 bytes of such an object were unsigned, or lay in an object of less alignment, or had another tuple between them that is gone now. Written as
unsigned for integers, as less alignment for floats. Changed 10, exact 2 / 0, rows 6 / 2; all ten are integers, the float form was not met. Probe vi1.

**68.6 A load through a parameter behind the store of that parameter.**
From section 32.4 (`ComputeReachesAndAliases` 101ca080): a parameter reaches no own object, a pointer loaded from memory reaches every own object whose address leaves the function anywhere. So after `t.a = p`, with `&t` handed on, a load
`*(p + 16)` may move in front of the stores into t, `*(t.a + 16)` may not, although both use the register of p.

**Inverse** (`mread`, right as an equivalent): a load through p that stands behind the store of p into such an object, with no store between that p may reach, is written through the member. No proof, the scheduler may leave a load
there for its own reasons; but the member only adds the order the bytes show. Changed 15, exact 10 / 0 (eight of them one template), rows 12 / 1. Probe mr1.

**68.7 Several objects in one place of the frame.**
How the end of a scope takes an object out of the alias sets (open in section 52, `LoCheckCallRetToJmp`, probes i6 to i9): `ComputeReachesAndAliases` 101ca080 walks the list with a stack of sets. At the begin of a scope (0x598) the variables of the scope whose
address was taken join the set of the scope around it, and the new set goes on the stack; at the end (0x599) it is taken off, if the scope had such a variable. A call (`ItfBuildCallInterf`) and an access through a pointer
nothing is known about (`IndirPas`) get the set on top. So no call behind a scope reads or writes the objects of that scope.

| Step | Routine | What it does |
|---|---|---|
| life of an object | `ComputeLocalLiveness` 100d4540 | from the first definition on some way to the last use; an operand through memory uses every object of its set; a write of the whole object ends the life in front of it |
| who may share | `ComputeLiveOnDef` 100d3980, `colorElemental` 10052ec0 | two objects are in each other's way when one is written while the other lives; an object looks through the cells from the one made last to the first and takes one that none in its way has and that is at least half its size, else a new one |
| place in the list | `AddStackElement` 10091770, `FindStackElementInTuple` 10091610 | size, then the references of EACH object; a tuple 0x577 ("dead here") does not count |

The temporaries of an expanded function are declared in a scope for every call, so three calls give three objects in one place, and the place is that of the one with the most references. One variable set three times has all references itself.

**Inverse** (`src/rc/rclow.lives.cs`; option `shared` for the count, `apart` for the text), **new**. The accesses to a range of bytes are cut into lives: a new one begins at a run of stores (two or more, or one of 16 bytes) that reaches the middle of the
range, behind a read or a use of the address, when everything read later was written by the run. `rcframe.fit` may take the references of the life with the most instead of the sum, at a small price; only when the chosen order needs that
is every life written as an object in a block of its own.
- Probe ap1: temporaries of an inline function, blocks written out, one variable set three times, the same in a loop: 5 of 5 exact, each with its own form; one form for all gives 102 or 103 differing rows.
- Game code: 63 of 8,000 functions have an object that is written anew in this sense. The order asks for the split in 1 (seed 31) and 2 (seed 4711), with the same rows as one object of twice the size, which the fit takes otherwise: the split
  gives the truer source, not more exact functions. The split everywhere: exact 8 instead of 12 (seed 31) and 10 instead of 12 (seed 4711), more rows in 32 and 21 functions, fewer in 6 and 7 (42 to 6, 82 to 33, 84 to 50). So one variable set
  again is the more frequent source, the other form is a choice of the search (axis `apart`).

**Not verified in the code.**
- The argument of one shift in `ActualsToFormals` and one in `CgiGetBlockIntrinArgAlign` 101536c0 (lost by the decompiler).
- Which routine splits a 16-byte struct whose address is not taken into registers.
- The setters of "shares with nobody" that belong to exceptions, buffer checks and profile runs were found by search and not read.
- The part of `ComputeReachesAndAliases` behind the points-to sets.

## 69. Questions, switches, known values and exits (checked against the code 2026-12-24)

Adds to sections 19, 20, 26, 32.1, 38, 44, 46, 48 and 51. Numbers as in the section on the stack frame: 8,000 random functions, seed 31, first text; "changed" = texts that differ with the rule switched off, "exact" with / without the rule,
"rows" = functions with fewer / more differing rows with the rule. "Round trip" = 417 functions with a known first list, printed from that list and compiled again (first list) or from the list behind the optimizer (optimized list).

**69.1 Which machine form a question gets.**
`QuestionLower` 10046840 moves the compare next to the question and asks three patterns for a price: `QuesTrySBBPattern` 10045180, `QuesTrySetCCPattern` 10045940, `QuesTryCMovPattern` 100468b0, in this order. The cheapest is written, at
equal price the one asked first. Prices when compiling for speed (tables at 10006114 to 1000614a, first byte of each pair), arms as (true, false), B any constant:

| Pattern | Price | When |
|---|---|---|
| cmov | 2, and 2 more for each arm that is a constant | always possible |
| sbb behind a borrow | 4 | (-1, 0); (1, 0) and (0, 1), but setcc costs 2 there |
| | 5 | (0, -1), (B-1, B), (A, 0) |
| | 7 | (B+1, B), (0, B) |
| | 8 | any other two constants |
| | 2 more | equality with a number other than 0 (a `sub` stands in front of the `neg`); an order compare that needs a load |
| setcc | 6 | the arms differ by 1 |
| | 8 | they differ by 2, 4 or 8 |
| | 10 | one arm is 0 |
| | 12 | any other two constants |

With two constants the cmov costs 6. So the sbb wins for (-1, 0), (0, -1), (B-1, B) and (A, 0), and only behind a borrow (`x != 0`, an unsigned order compare; behind an equality the borrow says "not equal"); the setcc wins for
(1, 0), (0, 1) and every other pair that differs by 1; all other pairs are a cmov between two registers. The setcc forms for 2, 4, 8, for one 0 and the general one are never written at speed. Probe st1, 31 pairs in 4 surroundings: the
form in the bytes is the one the prices give, 124 of 124. With one variable arm it is always the cmov. Everything dearer behind an `sbb r,r` was an operation of the source: `sbb; and variable`, `sbb; not; ..`, `sbb; and; add`.

**Inverse** (`sbbq`, `carried` in `src/rc/rclow.b.cs`), **corrected**: the first version took every constant pair, now only the forms that win. Probe sb1, 44 functions: 36 exact, 29 with the first version, 34 without the rule.
Changed 15, exact 2 / 2, rows 2 / 0. First texts of st1: 121 of 124 exact, the other three (-2, -1) behind setcc (`add r, -2`, never met in game code).

**The arms of the cmov.** The false arm goes into the target, the true arm is moved over it. Only when the true arm is the address of a symbol (leaf kind 3) are they exchanged and the condition inverted. A `?:` of the source stands in
the first list, and `AddrModes` 10062620 has by then given the first global address of every row that is no plain move and no argument a register of its own: only the address of a FRAME object is still a leaf there. A question
made of an `if` (`MscBuildQuestion` 1004e330) comes behind `AddrModes`: any address is a leaf. The address of a function never counts.

**Inverse** (`qaddr`, `swapped` in `rclow.cs`), **corrected**: two addresses: for an `if` the one in the target is the true arm; for a `?:` only when it is one of the frame. Changed 19, exact 6 / 0, rows 18 / 0. Probe qa1.

**One byte.** A question of 1 byte uses 4-byte registers, a constant arm by a plain move, the other by `movzx`. **Inverse** (`cmov2`, right): such a cmov whose low byte alone is read is a one-byte `?:`. Changed 2, exact 1 / 0.
Probe cb3: 0 rows with the rule, 10 without.

**A parameter that only a cmov reads.** The false arm of `return a < b ? x : y` is y's own register: `cmovl r9d, r8d; mov eax, r9d`. The register is read, because it keeps its value when the condition does not hold. The same
finding as 65.9, made independently here. The table of register accesses calls the target of a cmov "written" only, the one wrong entry among the 44 instructions tried. Probe st2, 64 forms: all exact, 32 before.

**69.2 Tests that are led past.**
`GoptConstantFoldCompareBlk` 101119f0, asked for every block by `GoptOptimizeBlock` 1005a0d0 (not in a huge function): a way into a block with a test is led to the outcome when the outcome is known on it, by a constant in the tested variable or
by the same compare with the same or the inverse condition in front. Conditions: the first instruction of the block is the load of the tested variable or the compare itself; the block lies further on; no other loop is entered; nothing
is volatile; the reader of the compare is no question.

So `r = C; if (a) r = s; if (r)` never leaves `cmov r,s; test r,r; jcc` in the bytes: the way with C would have been led past. `r = a ? s : C` does, a question is one row and no way.

**Inverse** (`csel`, `nested`), right as a choice: cmov whose old value is a constant, then a test of the same register = `?:`. It is a proof only when no statement stands between; with one both sources give the same bytes (cs1). Changed
40, exact 14 / 0, rows 37 / 3. (`qknow`, `asked`), right: the same when the old value is no constant but known on one way in. Only an `if` whose `r = d` stands elsewhere is excluded; `r = d;` directly in front of the `if` gives the
same bytes (qk1). Changed 7, exact 3 / 0.

**69.3 Joined tails.**
`FgCrossJumpRemove` 100b58e0 joins equal ends of two ways and may exchange which arm a jump leads to. The last assignments must have the same register and a compatible type (`Tuple::AreSameFinalLeaf` 100b55e0), so `mov r32, C` joins with
`mov r64, s`. `xor r,r` never does, its operands read the register.
**Inverse** (`crossw`, `zeroed`), right, the `xor` taken out of the condition: with a constant side the statement form would be a cmov (`MscQuestionCanBuild` 1004e420, `QuesNoJumpsNeeded` 10045050), so the exchanged form is certain; with a
value widened from 4 bytes both sources give the same bytes. Changed 29, exact 2 / 1, rows 6 / 1. Probes cw1 to cw4.

**69.4 Switch.**
| Question | Routine | Branch | In the bytes |
|---|---|---|---|
| which cases disappear | `SwTidyCases` 10165660 | the case label IS the default label, or the case begins with a jump to the default or to where the default jumps; `__assume(0)` as body | `case 3: default:`, `case 3: break;` without default, `case 9: break; default: break;`: gone. `case 3: goto D; default: D:` and `case 3: ; default:`: kept, the labels are two |
| a default at all? | `SwNoDefault` 10165830 | the default begins with an assume of the constant 0 | no bounds test, every case kept |
| table | `SwJumpTable` 101662b0 | smallest value not 0: value minus smallest in the variable itself; then `>` last unsigned to the default | the subtraction stands alone although the source has none |
| order | `SwMakeCaseList` 10048120 | ascending by value | the order of the source shows only in the bodies |
| dispatch | `LoSwitch` 10155030 | the address of the image goes into a register of its own for every jump through a table | the register holds it on until a call behind the switch |

**Inverse** (`swbody`, `src/rc/rcil2c.sw.cs`), right: labels stand in the bodies; a case at the place of the default is written as `case v: goto L;`, which keeps its entry; no bounds test gives `default: __assume(0);`. Changed 56, exact 11 / 10,
rows 11 / 2. Round trip 349 / 348 and 306 / 304. (`swval`), right: for lists of the compiler the value, the subtraction and the test are written as one `switch (value)`. 0 of 8,000 first texts; round trip 349 / 349 (2 functions more with
the same statements). Probe sw1.
(`swbase`, `imagebase` in `rclow.b.cs`), **new**: that register was taken for an argument of the next call whose parameters are unknown, because nothing else seems to read it (its readers went into the `switch`). A register that holds the
address of the image on one way to a call is no argument. Changed 3, exact 1 / 0, rows 3 / 0. Probe sw2: 8 of 8 exact, 5 before.

**69.5 Constants a register is known to hold.**
`MscClean` 1013fa90 with `MdmGetLoadedImmed` 101410b0 and `MdmRemoveOrModifyDef` 101414d0, behind the last flow changes: a register holds C behind `mov r,C`, `xor r,r`, `or r,-1`, and on the way that falls through a `jne` directly behind
`cmp r,C`, `test r,r` or an add, sub, and, or, xor, inc, dec with result r (not neg, shifts, products). A later load of C goes when it is not wider than what was compared. A label empties the memory.

So `if (h()) {..} else return 0;` ends in `jne L; epilogue` with no `xor eax,eax`. A function without a value never has that jump: its exits are joined, and `je exit` goes to the common one.

**Inverse** (`exj`, `knownhere` in `rclow.d.cs`), right, **one condition added**: an epilogue behind such a `jne` returns the constant; not when another way leads to it. Changed 7, exact 6 / 0, rows 7 / 0. Probe ex1: 14 forms without a value all
`je`, 14 with a value all `jne`; ex2: exits that several ways reach keep `xor eax,eax`, 10 of 10 exact.

**69.6 A relation that goes through a register before it is tested.**
`b = x < y; .. if (b)` is one jump when b has exactly one definition and one use (`GoptSingleUseCopyProp` 1010c770: at a block with more than one way in every other candidate is given up; symbols whose address was taken are left out).
`setcc r; test r,r; jcc` therefore says: a second reader or definition that is gone now (`twice`), or a variable whose address was taken (`aref`). With a `lock` instruction or a volatile access behind they differ: `ComputeReachesAndAliases`
101ca080 lets a volatile access read and write every symbol whose address was taken, so `RewriteAsGlobregs` 100e1f70 keeps a store into its cell. No game function has that store (0 of 27 places).

**Inverse** (`aref`, `aliased` in `rcclean.cs`), **corrected**: not when a locked instruction can follow; `twice` (`retested` in `rclow.c.cs`) takes over, now also for a relation widened to 4 bytes. Against the first version: changed 19, exact 2 / 0,
rows 15 / 4. Elsewhere both give the same bytes: a choice of the search. Probes tw1 to tw3.

**69.7 A last call with stack arguments that became a jump.**
`LoCheckCallRetToJmp` 1016cfe0, asked by `LoFinalTryCallRetToJmp` 1016cba0 for a call right in front of the epilogue, has a branch for calls that hand over more than 32 bytes:
- the own parameter area must be at least as large as the arguments, otherwise no jump;
- for every stack argument: the callee is known not to use it (`MscParamIsDead` 1016d9d0), or a move into its place stands between the call and the call or branch in front of it; otherwise no jump;
- the own parameter of the same number must not be read between that move and the call, otherwise no jump (tj1, b11x and e7: two parameters handed on crosswise stay a call).

Then `LoFinalTryCallRetToJmp` makes the cell of that own parameter the target of the move. A move that only puts the own parameter back in the same width (`ArgumentIsSameSlotParameter` 1016dad0) is taken out; a parameter of 1 or 2 bytes goes
through `movzx`, its width differs, and it stays: `movzx eax, byte [rsp+28h]; mov [rsp+28h], al; jmp`. The frame keeps the room for the outgoing arguments, because it was a call when the frame was laid out.

**Inverse** (`outj`, `jumped` in `src/rc/rclow.cs`), **new**: a store in the block of the jump into a cell of the fifth or a later own parameter that nothing reads any more is the argument of that number; the cells below it without a store hold
own parameters handed on; the first four are handed on as they are; the function has at least as many parameters itself. Not when the address of the cell is taken. Before, such a store was read as a volatile local or dropped.
Probe tj1, 20 functions: 19 exact, 5 without the rule. Census: 23 of 16,000 functions have such a store, none of them was exact;
with the rule 19 are. Seed 31: 13 more exact, none lost, rows 14 / 2; seed 4711: 6 more exact, none lost, 7 / 0. The two with more rows (28 to 36, 40 to 42) hand over the right arguments now, their registers differ for another reason, not looked at.
A call whose stack arguments are all own parameters in their own places leaves only `jmp`: the text without them gives the same code, so they are not written.

**69.8 Rules of the printer for lists of the compiler.**
- `symal`, **corrected**: a 16-byte copy is one aligned move only when both sides are known to be aligned (`LoIsXmmMbMove` 100464e0). A local gets `__declspec(align)` only when the record says that the alignment was written; the one of the size
  table comes back by itself, and written out it would keep the compiler from raising two whole objects to 16. Probe al8, 14 functions: 12 with the same code, 5 without the rule. Round trip 349 / 347 and 306 / 306.
- `vecnest`, right, no effect on the bytes: a vector result with one definition and one reader is written into its reader. Round trips and 15 probes equal with and without.
- `form` is no rule but an axis of the search: loops as they were, test at the bottom only, every jump a goto.
- `early`, `elabs`: tests written as `if (R) jump` to one place behind. Right as a form. The sign is the order of the two arcs: `FgJumpInvert` 10048620 turns the test over the jump, and `FgChangeSink` 100b7280 puts the changed arc at the head
  of the list. `goto`, `break` out of `do .. while (0)` and `return` of a function put in line give one and the same list (el1), so writing it as an inline function is a choice of the printer and proves none in the source. It is not the inverse
  of `CleanupInlinee` 100a38c0: the exit jump 0x54e that routine turns round is made by `RdrFunction` 1014a5a0 behind a call that never comes back, and its inverse is the declaration `noreturn`. Round trip with / without: `early` same code
  350 / 350 and 306 / 306, same flow graph 327 / 315; `elabs` 350 / 350 and 306 / 306, same statements 280 / 281.
- **New**: when the part written as an inline function calls the function itself, the function is declared in front of it. Round trip 349 to 350, the text did not compile before.

**No inverse.**
- A constant loaded although the register is known to hold it: the value is wider than what was compared (`xor eax,eax` behind `test eax,eax`: 8 bytes). 11 places in 8,000 functions, 3 at exits.
- A `?:` between two frame objects: which address the compiler counted first decides the layout. 4 of 8,000.
- A question of 8 bytes whose `and` is written with 4 bytes is read as 4 bytes.
- Early `return value;` of a function put in line: the arcs stand in another order than in the nested form the printer writes.
- A struct whose alignment was written below its own (`symal`, probe al8 q2).

**Not verified in the code.**
- `SwSplitList`, `SwJumpTableSplit`: how the split is chosen from the runs. No reader rule for the binary search.
- The order in which `GoptOptimizeBlock` reaches a block a second time after a way was led past.
- `SwUseIgnore` 101e65f0 (whether the "no default" mode is given up): the table it jumps through is not read. What comes out is the switch of a source without the assume (sw2), so nothing has to be undone.
- Where the return of a function put in line becomes a jump (`SubstituteReturnExpr` 10191ac0): not read for this; only the lists were compared.

## 70. Loops: the count, the index and the stepped addresses (read and checked 2026-12-24)

Supplements 28 and 63, 64. Order of the passes: `GlobalOptimize` 1009c270 runs `Vectorize`, then `LurUnroll` 100866b0, whose first step (`LurClassifyNests`) widens indexes (`LurHoistConverts` 10049d40) in every loop, then
`LoptOptimizeLoop` 1015d8c0: induction variables, count, combining, strength reduction, clean-up, test replacement, address modes, counted loop. The inverse stands in `rcloop.b.cs` (`natural`); each part has a switch `lp_<name>`.

**70.1 When a loop has a count (`noteq`, `turn`, `pair`, `bystep`).** `LoptCalcLoopLength` 10162900, asked by `LoptFinishLoopCount` 10159870:
- relation `<` or `<=` with a step above 0, `>` or `>=` with a step below 0; `<=` not against the largest value of the type, `>=` not against the smallest;
- `!=` when the step is 1 or -1, whatever start and limit are; with another step only when start, limit and step are constants;
- `==` never;
- a step below 0 exchanges start and limit before the difference is taken;
- when the guard in front of the loop is not marked as the loop's own copied test: only a constant count is returned.

  `LoptOverflowIV` 1015b100 is asked in the same place, but its answer decides only whether the index may be widened and whether the test may be replaced. It does not refuse a count. The sentence "`!=` has no count when start and limit are
  not known" was wrong.
  `LoptCountCalculator` 1008b4c0 builds the count: end - start, -1 for a strict relation, + step when the compare stands in front of the step or both ends are constants, then without a sign divided by the step, + 1.
  *Left in the bytes*: the count in a register, the relation only in the guard. From 0, `!=` and an unsigned `<` leave the same guard: `<` is written. A count made of two sign extensions is a 4-byte index with a sign.
  The exchange hides the direction: an address that starts at the limit and runs down shows it (`turn`).
  *Probes*: `i != n` counts down for 4-byte, 8-byte and global limits; `i != n; i += 2` does not; without a guard the index stays.

**70.2 Which counter is the source's own index (`self`).** `LoptCountedLoop` 10157900 makes a new counter from the count when the index is read by its step and its test alone. It leaves a loop alone that already runs down to 0
in steps of 1. Its counter (`LoptMakeLoopCountTemp` 10157b50) starts in the landing pad and has 8 bytes without a sign (`LoptInit` 1015bbf0).
*Inverse*: a counter that ends with `dec; jne` and is read in the loop, or starts further away, is the index of the source, which ran down to 0. These two were reasons to give up before. One exception stays: an 8-byte counter that
starts at the zero extension of 4 bytes is always the pass's own (70.3).

**70.3 Which index is widened (`alone`, `above`).** `LurHoistConverts` makes an 8-byte twin of a 4-byte index:
- the loop needs a linear test (`LurLinearTestWithAnalysis` 10088d90): `<` `<=` with a step above 0, `>` `>=` with one below. `!=` counts only while a flag is set that nobody but the vectorizer sets. So an unsigned index with `!=` is
  never widened (recorded: the routine answers 0 for `!=`, 1 for `<`). The rows of `LurIVMayOverflow` 1004a470 for `!=` are right but never reached from here;
- the walk starts at loads, stores and the test at the end of the loop (`LurHoistAddr` 1004a010). An address that is only handed on does not start it. A conversion with a sign is always taken; one without a sign only below a
  multiplication, or an addition with a constant or an address;
- the compare is widened too when one of its sides has no other uses than phi, addition, subtraction and compare (`LurIsWideningComparison` 1004a240). `i * 12`, a stored `i` or `i` as an argument keep it in 4 bytes.

  *Left in the bytes*: a count with a sign extension when index and compare were widened, else with a zero extension.
  *Inverse*: a zero-extended count over a signed index says that no address of a load or store came from the index, unless the index has one of the other uses just named; then the bytes leave it open. The loop is turned back in both cases;
  its addresses stay pointers of the source (`alone`). An address that is handed on gives the
  same bytes from an index as from a pointer that steps by itself (four pairs of probes): both are candidates, the pointer is written. Two things contradict this reading, and the loop is refused as before: a start that is computed behind the guard,
  because the source's own would stand in front of it, and a difference to such a start in the landing pad, because `LoptCombineInductionVariables` 1015f1c0 makes it when one address takes the place of another.
  An unsigned index that runs down to 0 beside a stepped address had `>`: `!=` has no linear test, and both end as `dec; jne` (`above`).

**70.4 Which stepped address comes from the index (`neg`, `atop`, `atom`, `same`, `indmem`).**
- `LoptInit` turns `-x` into `x * -1` and `constant - x` into `x * -1 + constant`, so `p[n - 1 - i]` is a stepped address with a negative factor. An address that runs against the index may as well be the source's own pointer. Only a start
  that holds the limit, scaled, says that it is the index (`neg`). Five spellings of `p[n - 1 - i]` give the same bytes.
- `LoptInsertIVUpdates` 1015e410 steps the address where the index is stepped. A step in front of the reads was therefore written in the source, unless the index itself is stepped at the top of the body, as in `while (n--) p[n]`. That is
  read only when the start holds the index's own start and the relation is strict, not `>=` or `<=` (`atop`). Without these two conditions the destructor loops of arrays were taken for it: 5 exact functions lost.
- a 4-byte sum that was extended as a whole is one term, in the start of the address and in that of the index (`atom`).
- `LoptBuildAddressModes` 10161000 puts pointer + constant back into its uses when the pointer is read in the loop anyway, and base + index * 1, 2, 4, 8 + constant when the 8-byte index is. So a pointer + constant that stands beside its
  own pointer is no product of the pass (`same`: refused), and an address read by loads and stores alone beside an 8-byte index is a variable of the source (`indmem`, in `rcvar.indvar`, which had joined the two).
- the start of an index address is written (base + constant) + n * S; a pointer of the source with a constant added in the landing pad is n * S + constant + base. The order shows from a scale of 16 on; for 1, 2, 4 and 8 the bytes are equal.

**70.5 Between guard and loop.** Values between the guard and the loop would have been computed in front of the guard if the source had them there. At the very start of a function that is no evidence: `MdmEarlyExits` 10252c60 moves the
first test in front of all of it (inverse: option `front`). An own rule for the loop on top of `front` changed 0 of 8,000 functions and was taken out.

**70.6 No sign of the source.** `EncSetOffsets` 1011bd10 pads a loop label to 16 bytes when `AlignmentWins` 101965f0 says so: from the 9th byte of a 16-byte block on always, before that not when all instructions of the first 16 bytes, or
more than 4 of them, fit into the block. This follows from the sizes of the instructions, not from `do`, `while` or `for`.

**70.7 Numbers.** First text, compared with the program before these changes: 8,000 functions of seed 31: 5,711 exact before, 5,714 after; 3 gained, 0 lost, 9 with fewer rows, 3 with more. 8,000 functions of seed 4711: 5,635 and 5,636;
1 gained, 0 lost, 5 with fewer rows, 3 with more. What becomes of the `do` loops of the first sample (functions, exact ones among them; the column "before" was counted with the program before `front` was added):

| reason | before | after |
|---|---|---|
| all or some turned back | 419, 167 | 508, 229 |
| zero extension | 130, 55 | 35, 14 |
| count is read | 14 | 4 |
| count starts further away | 6 | 3 |
| no constant step | 284, 90 | 284, 91 |
| test | 152, 76 | 152, 76 |

Of the 89 functions more with a loop turned back 62 are exact, and most of them were exact as `do` loops too: the gain is a text closer to the source, hardly more exact functions. Probes read back: 233 of 292 exact before, 260 after. One rule switched off at a time:

| rule | probes whose text changes | exact with / without it | of 8,000 functions changed | exact with / without | fewer / more rows |
|---|---|---|---|---|---|
| `pair` | 23 | 22 / 10 | 0 | | |
| `neg` | 22 | 20 / 15 | 0 | | |
| `turn` | 12 | 12 / 8 | 0 | | |
| `self` | 1 | 1 / 0 | 5 | 2 / 0 | 2 / 1 |
| `above` | 2 | 2 / 0 | 1 | 1 / 0 | 1 / 0 |
| `atop` | 7 | 5 / 4 | 1 | 1 / 0 | 1 / 0 |
| `alone` | 45 | 42 / 42 | 92 | 59 / 59 | 2 / 1 |
| `noteq` | 14 | 14 / 14 | 1 | 0 / 0 | 1 / 0 |
| `indmem` | 2 | 0 / 0 | 3 | 1 / 1 | 2 / 0 |
| `over` | 0 | | 2 | 0 / 0 | 2 / 0 |
| `same` | 0 | | 1 | 1 / 1 | 0 / 0 |
| `atom` | 2 | 2 / 2 | 0 | | |

`same` and `over` have no probe that shows them. `atom` acted on 13 functions while another rule, since taken out, was there; now on none.

**Not verified in the code.**
- Which of several addresses with equal steps stays when the pass combines them (the order of the starts in the landing pad): not part of this check.
- The reasons "no constant step" (284 functions) and "test" (152): the conditions were read, not each refusal. The copied test in front of a loop (`LgZtripTest1` 100496c0) was read in part.
- `p[i]` beside `p[i - 1]` with an unsigned index: the lifted text keeps two pointers and is not exact (two probes, 21 rows). The place of the starts behind the guard would show the index; no rule uses it.
- A 4-byte variable that shares the register of the counter (part of the reasons "count is read" and "count starts further away"): seen, not inverted.
- Two rules without any effect were taken out again: the start of an address that shares its value with the count (no probe changed, two functions worse), and a stepped 4-byte multiple of the index, `i * 12` (exact with and without it).
- `GoptConstantFoldCompareBlk` 101119f0 (`idle`), `SsaGoptPartial` 1008eb30 (`again`), `FgTryHeadMerge` 100b4540 (`far`), `GdfRemoveDeadStores` 1009ea20 for loops (`acc`): the rules that name them were not compared with the code.

## 71. Places that are read again: which pointer, which value, which type (read and checked 2026-12-24)

Checks and completes 48.3 and the rules `own`, `link`, `twin`, `onpl` (`rclow.g.cs`). The global optimizer (`GlobalOptimize` 1009c270) keeps a table of values. A load whose place is in the table disappears. When the bytes load a
place twice although nothing visible changes it, the two accesses had something the table keeps apart. Each of the four rules is one such reason. They run in the order `linked`, `onplace`, `ownptr`, `twins`; each has a switch of the
same name as an alternative (`=0`).

**71.1 Do two accesses meet?** `ItfPasInterf` 100de4f0 gets the numbers of the two accesses and asks in this order:
- number 2 meets nothing; number 3 meets only number 3; equal numbers always meet; number 1 meets everything;
- both are numbered accesses (a number at or above the first one given to a pointer variable) with the same base number: they meet only when their byte ranges overlap;
- otherwise the sets of their alias classes are compared; a class of one kind that is known to be a pointer does not meet the other kind.

  The question about the base number stands behind a flag of the thread block. The flag is set when a compile begins and is off only while `LoptCheckBlockMoveInitInterf` 10158520 asks its own question. So the answer "other offset
  through the same pointer: does not meet" holds in every pass the rules stand for.

**71.2 The number of a pointer variable (`own`).** `GetDerefIndex` 100d3340 keeps a list of numbers per pointer variable:
- the same definitions reach both accesses (`ItfSameValue` 100d3790): the same number as before;
- several definitions reach it, or it is `__restrict`, or it can still be shown to be alone: a new number;
- its one definition is a plain copy of another tracked pointer variable (`GetCopy` 10196810: operation 0x510, the source is a symbol with the pointer bit): the number of that variable;
- every other definition (an addition, a load, a call, a temporary): a new number;
- at most 6,072 numbers are given. After that every new variable gets number 1, which meets everything.

  *Left in the bytes*: `q = w + d` has a number of its own, so every store through w may hit `[q]`, and the place is loaded again behind it. The `this` of an expanded member function is such a variable only when the function uses it more
  than once; used once, the argument stands in its place from the start (recorded: `x = v; o->c = w; y = x + 1` in a member function loads x again, `set(v)` and `get()` one behind the other do not).
  *Inverse*: a place that is loaded again although only stores through the same variable to other offsets stand between is reached through a variable of its own (`own`); the alternatives `more` and `store` give the variable to one of the
  stores instead. The bytes do not show which of the two had it: a choice, not a proof.

**71.3 A variable that is stored (`link`).** `GoptCopyPropagation` 1005aca0: when a load behind the store `[p] = v` has become a copy of v, v is put on the kill list of that access (`HshAddToKillList` 1015dcf0, once per access). From
then on every assignment to v ends what is known about the place, also one that stands in front of the store.
*Left in the bytes*: a second load with nothing but an assignment to v between.
*Inverse* (`link`): the uses of v behind the store were reads of the place.

**71.4 Two names for one address (`twin`).** `HshFindEntry` 100a1f20 finds a value only for the same operation, the same type word (class, sign, size) and operands that are equal leaf by leaf: symbol and offset. For an operation that may
be exchanged the other order is tried too. So `(w + d0) + n` and `w + (d0 + n)` are two values, and a pointer that was read twice from its place gives two of everything computed from it, unless the second name is replaced by the first in
time. `GoptCanCopyValue` 1010f280 lets a named variable take the place of a temporary only while a flag is set that is off in the third sweep.
*Inverse* (`twin`): the accesses behind the second load go through a pointer to the object around the place (`part`), or through a second read of the pointer (`read`). Floating point and vector places are left out: the register allocator
loads such a value again by itself.
It also explains a store followed by an operation in memory on the same place, `mov [p+8],x; and [p+8],7`: the source worked on the place through a pointer variable, `q = &p->b; *q = *q & 7`.

**71.5 A store that ought to be dead (`onpl`).** A store through a pointer can be taken out at two places.

The optimizer: `GdfInstrLiveDead` 100a0490, called by `GdfRemoveDeadStores` 1009ea20. The store goes when
- the same block writes a place with the same address expression again, leaf by leaf,
- the address expression is not changed in between,
- no source operand from the next instruction on, up to and including the second store, may meet the place (`ItfUseInRange` 1016da30),
- the statement has no other effect.

The peepholes: `PpSsaDeadStores` 1007cec0. `PpSsaStCollectCandidates` 1007cf10 keeps a list of stores of a register through a pointer. A later instruction whose source may meet the place takes the store off the list; a later store that
covers the place takes the store out of the function. Before that, `PpSsaIndirLoad` 10073630 has replaced loads by the register that was stored. It asks `MscCanResizeRegisterToSize` 10074e50 whether the register serves the size of the
load: an xmm register does for 4 and 8 bytes, not for 16 (recorded: asked twice, twice no; the same source with a double: six times yes).

  *Left in the bytes*: two stores to one place, the second value made from the first, and no load between.
  *Why it can happen*: two things together. The optimizer did not know the value at the place, so the load kept the first store alive. And the value has 16 bytes, so the load outlives the peepholes as well; `MscClean` 1013fa90, behind the
  register allocation, reads the register instead, and nothing looks for dead stores after that.
  The optimizer does not know the value
  - when the place is read as another type than it was stored as (`GoptCanCopyValue`: the type words differ): `*(__m128*)P = v; *(__m128i*)P = f(*(__m128i*)P)`;
  - when it is read through a pointer variable: `q = &p->v; *q = f(*q)`. `[q]` and `[p + 16]` are two access entries. The load survives the third sweep (recorded for whole numbers and for vectors).
  *Inverse* (`onpl`): the second statement reads the place with the other type, or through a pointer of its own when the value has 16 bytes and the offset is not 0.
  *Corrected*: the second case had no condition on the size and was explained by an expanded member function. For up to 8 bytes the peepholes remove the first store (one exception among the probes, not explained: a `char` at `p[i]` keeps both). And in an expanded member function the first sweep writes the
  address for `this`; the access then takes over the number of the store that is known at this address (`GoptOptimizeInstr` 1005a7a0, recorded: number 39 becomes 38). Two stores with a whole number made in a register say nothing.

  | second statement (after a store to the same place) | up to 8 bytes | 16 bytes |
  |---|---|---|
  | `q = &p->b; *q = f(*q)`, f has a form in memory (`and`, `add`, `shl`, `not`) | store, then the operation in memory (`twin`) | - |
  | `q = &p->b; *q = f(*q)`, f has none (`imul`, `idiv`, `mulsd`; with 16 bytes `rcpps`, `sqrtps`, `addps`, `paddd`) | one store | two stores |
  | `p->m.f()`, expanded | one store | one store |
  | `p->b = f(p->b)` | one store | one store |
  | read as another type | not tested | two stores |
  | second value independent of the first | one store | not tested without a load between |
  | first value a constant | store, load, operation, store | not tested |

**71.6 Numbers.** Probes read back, exact in the first text with all rules, and with one of them off:

| file | all | `onpl` off | `twin` off | `own` off | `link` off |
|---|---|---|---|---|---|
| ds1 (10) | 7 | 7 | 6 | 7 | 7 |
| ds2 (7) | 3 | 3 | 1 | 3 | 3 |
| ds3 (10) | 7 | 1 | 7 | 7 | 7 |
| ds4 (11) | 9 | 3 | 9 | 9 | 9 |
| ds6 (26) | 23 | 23 | 16 | 23 | 23 |
| ds9 (17), vectors through a pointer | 15 | 9 without the second case | | | |

The same on 8,000 functions (seed 31), one rule switched off: `twin` 74 functions change, 12 exact with it and 8 without, 31 with fewer rows and 14 with more; `own` 34, 4 / 2, 16 and 4; `onpl` 6, none exact, 3 and 2; `link` 6, none exact,
rows equal. The new condition of `onpl` lost no function in two samples of 8,000.

One function in each file is a helper with a call (5 rows in all of them: the order of two calls in a sum) and says nothing about these rules.

**Not verified in the code.**
- Who fills the set of variables that `GoptSingleUseCopyProp` 1010c770 works on. The sentence "a variable read once goes into its use" rests on probes.
- Which step lets a repeated load disappear when a register is free between store and load: `PpSsaIndirLoad` and `MscClean` do such a thing, but the probes behind that sentence were not recorded.
- `(w + d0) + n` with d0 = 0, and the place itself as d0: probes only.
- Why the first sweep writes the address for `this` and not for a named variable `q`: seen in the records, the condition was not found in the code.
- The probes of `link` and the older ones of `own` were not compiled again in this check; their routines were read.
- A shift in memory (`shl [p+8],3`) is printed as `* 8`. The product has no memory form, so that text gives one store (3 rows). Not corrected.

## 72. What a call touches, how far a block reaches, and the number of a variable (read and checked 2026-12-26)

The rules of this section were found by printing the compiler's own first list back as C++ and running both texts through the model of the compiler (`rc whatif`), step by step. Each names its routine; the switch turns the rule off in the printer.

**72.1 Callees that touch only what they are given.** `ItfBuildCallInterf` 100d0d40 asks the callee's front-end record for the mark of `__declspec(noalias)`. With it `ItfBuildNoAliasCallInterf` takes over: a local whose address is handed over does not become visible to later calls, and other memory keeps its values across the call. A callee
whose body stood in front in the same file has the same effect through its summary, so the mark stands for "the body was known" as well. Printer: `RCPR_noalias`. In the bytes the mark shows as values kept in registers across a call; the reader tries it as an alternative (`vowed` in `rcalt.cs`, switch `RCALT_vow`): of 16 functions
with the mark 6 come out exact from the bytes, five of them had 27 differing rows before.

**72.2 `__restrict`.** `WpaBottomUpLocalProcessFunc` 1010daf0 reads the mark of a pointer variable; its accesses then meet no others. Printer: `RCPR_restrict`.

**72.3 How far a block reaches.** `ComputeReachesAndAliases` 101ca080: a block that declares a variable whose address is taken opens a "touched by anybody" set of its own between its two marks. So the braces must stand where the scope begins and ends in the list, not around the lines that name the variable. Printer: `RCPR_reach`.

**72.4 Members of unions and base classes.** `RdrSetUnionAccess` 100b8920, asked by `RdrOpField` 100b86e0 for a member of a union: behind a calculated address the access is marked, behind a plain variable the variable's own mark is copied. The step to a base class behind a calculated address carries the mark too, without the mark of a member.
A marked access is not told apart from others by its type. Printer: `RCPR_unionacc`.

**72.5 Arguments that were never moved.** `MoveExpr` 100b8d10 (used by `ActualsToFormals` 10060930) leaves the operands of a tree calculated right to left, however often the tree is moved. A tree with several calculated operands that runs left to right was never moved: it stood in a variable in front of the call, the object of a `const T&`
parameter or the result of another expanded call. The helper gets a `const T&` parameter. Printer: `RCPR_unmoved`. Probes `mo/m1`, `mo/m2`.

**72.6 The number of a variable.** Operands of equal rank are ordered by a hash of the symbol's number (`OptCmpHashVal` 100aabb0, `OptHashNode` 100ac8c0; section 8). A variable gets its number at its first mention in the body (`getsym` 10123ee0), in groups: the first 31 locals, then other groups; globals have a group of their own. Variables of an expanded callee
are numbered when it is expanded, so they come behind all variables of the function itself. The statement `(void)x;` at the top gives `x` the next number and leaves nothing in the list (`SduRemoveNoEffect`; probe `nu/n1`, lists equal but for the numbers). So a text can choose any order among its variables.
Not reachable that way: numbers against globals and against temporaries, which depend on how much was expanded in the source. Six known functions have the true list and still other bytes for this reason. Printer: `RCPR_numbers=1`; it wins and loses nothing on 412 functions, so it is off.

**72.7 `new T(x)`.** The test of the pointer and the constructor are a `?:` with jumps (`RdrQuestionOp` 10112720): a temporary of the compiler is written at the end of both ways. When the first way holds a whole expanded constructor, the printer writes it as a helper that returns the pointer, and the pair as `p ? h(p, x) : 0`; when nobody reads the value the
statement stands alone. Printer: `RCPR_arms`. Two functions get the true list by it, their bytes still differ by 72.6. A constructor that writes an object of the caller is left as `if` / `else`: a reference would leave address steps in the list that the source does not have.

**Numbers.** The true first list printed and compiled, 412 known functions: 350 the same code before these rules, 359 with them, none lost. With the optimizer's result list undone and printed (408 functions): 314, 306 before.

## 73. A call replaced by the body of the function (read, modelled and proven 2026-12-26)

Routines: `InlineInlinee` 100ba7b0 with `GetCandidateInsertionPoint` 100600f0, `BuildArgMap` 100b9e10, `ExamineInlinee` 100bb180, `NumCanSubstituteActualAddresses` 1017c9f0, `SubstituteActualAddresses` 1008ba80, `RewriteFormals` 100b99e0 / 100b9ac0,
`ActualsToFormals` 10060930, `UseCallDst` 10197c30, `CleanupInlinee` 100a38c0, `PropagateFlags` 100ba640. Models: `src/model/Inline.cs`, `src/model/InlineBody.cs`. Proof: 5,228 expansions in the 417 known functions and 254 in probes, every list and every number of a variable
as the compiler makes it. Not modelled, only read: which calls are expanded (`InlCallGraphDecision` 1010af70, block counts 10065100), returned structs (`MscRVOProcessFunc` 10095540), struct arguments built in place.

**73.1 Where the body goes.** In front of the whole statement that holds the call. What the statement calculates in front of the call and what a real call of the body could change is calculated first and kept.

**73.2 What stands for a parameter.** The argument itself (constant, address, variable, memory read, expression) when all of this holds: nothing between the argument and the call changes it; nothing anywhere in the body changes it, places behind the last reading included; memory
is not told apart here, so every store in the body rules out a memory argument; the parameter is not written, its address is not taken, it is not read in another type or in parts. A memory read or an expression goes in at its FIRST reading only. An argument with an effect goes in only
when nothing but straight code stands in front of that reading. In every other case the parameter becomes a nameless variable of the caller.

**73.3 Order of these variables.** They are set directly behind the insertion point, last parameter first. Operands of a tree that moves are taken from right to left, however often it has moved.

**73.4 The result.** One `return` and an expression that may move: the expression stands in the statement in place of the call. Otherwise the variable the call's result is copied to takes it, when its address is not known and the body does not touch it; otherwise a new nameless variable.

**73.5 Addresses.** A parameter that is only used as an address and gets the address of a variable: the access becomes a plain access of that variable, so a local handed over by reference stays a register candidate.

**For the way back.** An expansion printed flat gives the same list when the arguments follow 73.2 and 73.3. Its marks in the bytes: a member read in front of a real call of the same statement; argument sums calculated before the stores of the body; the operand order of a returned expression. The reader has no
rule that uses these marks yet.

**73.6 An ending that is written twice** (rule `exb`, extended). A conditional jump BACK to a block that ends in a return and lies in no loop: `FgDoCommonTailMerge` 100b4e10 joins a whole block with an equal one whatever it holds (`FgTailMergeWithoutCheck` 10197990), and `FgCodeMotion` 10048d90
part A pulls it up behind the first jump. The reader writes the ending at both places, as the arm of the `if`. 8,000 random first texts: 9 changed, 8 exact with the rule, 7 without, none lost. `exb=ret`: only blocks that hold nothing but the return, as before.

## 74. Marks in the bytes that say how a compare and a stack store were written (read and checked 2026-12-26)

**74.1 `ja` / `jbe` against 0** (switch `RCLOW_unsigned`). An unsigned `x > 0` and `x <= 0` stay unsigned above / below-or-equal through the optimizer. Behind it they become `jne` / `je` at two places, and both need a compare that ends as `test r,r`:
`PpSsaExtraCompare` 1018b170 (cold 102ceb72: a compare with a register known to be 0) and `PpSsaNotUseCarryOverflow` 10080510 (asked by `PpSsaTest` 1007ff90 for `test r,r`, also when the `test` stays). When the flags come from an `and`, `or`, `xor` or a `test` with two different sources,
`PpExtraCompare` 100b17c0 drops the compare and links the jump to them with whatever condition it has. So `ja` / `jbe` / `seta` / `setbe` behind these is a written unsigned `> 0` / `<= 0`; `jne` / `je` says nothing about which of the two forms it was only behind `test r,r`.
Probes: `(n & 8) > 0` gives `ja`, `(n & 8) != 0` `jne`; `n > 0` in a register ends as `test r,r` + `je`; a compare of memory with 0 keeps `jbe`. 8,000 random first texts: 4 changed, 2 more exact, none lost.

**74.2 A stack store nobody reads** (switch `RCLOW_keeps`). `GdfRemoveDeadStores` 1009ea20 removes a store to a local that no later instruction can read; one that is still in the bytes belongs to something the compiler has to keep: an object whose address is known outside, a volatile variable,
or a variable an exception handler reads. The reader takes the first case when the store lies directly behind an object whose address is used and the function has no handler: the object is that much larger. A second store to the same volatile cell is kept as well.
8,000 random first texts: 16 changed, 1 more exact, none lost, 13 with more differing rows. Without the limits 13 were lost, all cells of handlers.

## 75. Steps the search did not have, found on near misses (2026-12-26)
Each was found by hand on a game function whose text was 1 to 8 rows off, and is now a general step of the search (`rcmut`, for texts that are close, or `rcways`).

| step | what decides it in the compiler | state |
|---|---|---|
| the function itself has `...` (`rcways.dots`) | `MdmGenProlog` 10092c80 stores the registers of the open parameters to their home places in front of everything else (model `src/model/EntryExit.cs`); `va_start` is the intrinsic 0xdd, the address of the last named parameter + 8 | routine read and proven; the reader wrote fixed parameters |
| one type of a parameter or result, also inside the type of a function called through a pointer | the conversion stands in the first list (chapter 02); which copy or extension is left is decided by the lowering of conversions (13) and by the order rules (20) | conversions read; no single routine named per case |
| `x > 0` without a sign for `x != 0` | `PpSsaNotUseCarryOverflow` 10080510, see 74.1 | read and probed |
| two stores of 0 of half the size for one | `PpSsaCombineStores` 1007de40 joins neighbours of one size; both constants equal and the first store's register from `xor r,r`: the joined store writes that register in the double width, else a literal | read and proven (model of the late pass) |
| a bound one further with the other relation | both forms reach the code unchanged unless a folder turns them | **not verified in the code** |

Seen, no rule made (3 of 600 functions): a difference of two addresses (`a2 - a0`) in a loop that `LoptCombineInductionVariablesCommonBase` 10159ab0 made of `a0 + i * k` and `a2 + i * k`, where the
second address was calculated inside a condition (`new (&a[i]) T(b[i])`, 0x141a61860). The rule for joined counters in `rcloop.b.cs` only takes the ones outside.

## 77. The late passes asked backwards (2026-12-28)
(Section 76 is kept free for the corrections of 26 December.)

A late pass takes a list and facts about it and makes the next list. Backwards the result is known (the bytes) and the list is known up to the facts that left no instruction of their own. So the question to every pass is: **which fact in front of it has to be
different so that it gives what the bytes show?** The forward model of the pass is the judge: a fact is changed inside the model, the pass and all behind it run (about 10 ms), and the outcome is compared with the bytes. No known source is needed. The answer goes
into the text, and the real compiler has the last word.

**77.1 The scheduler** (`model/ScheduleWhy.cs`; `Schedule` 100bf7e0, `DagBuildGraph` 100e29e0, `SchSelectInstrs` 100e5600, `SchAddToReadyList` 100e5ea0, end of a stretch `SchmdTupEndsSchBlock` 101889a0). At the first instruction that is not the wanted one, the rules
of the choice say why it was passed over, and that names the fact:

| the bytes show | fact in front of the pass | in the source |
|---|---|---|
| an access could not pass another one though both use one pointer at different distances | the two places may touch: the access has a base number of its own (`GetShapeAndOffset` 10055b00 stops at a named variable) | the address had a pointer variable of its own |
| of two independent instructions with one weight the other one came first | their order in the list | the order of the statements |
| a stretch ends where the list has no end | a mark between the two (0x577 and others) | an object's end of life, a barrier |

Measured on first texts of random functions that have the game's instructions in another order: 159 of 202 stretches explained, 108 of 218 functions exact after the change went into the text. Open: 43 stretches, and 26 functions where instructions moved from one block to another
(not the scheduler).

The reader uses this itself (`rc/rcback.cs`, switch `RC_BACK=0`): the first text is compiled, its list is compared with the bytes by operation and operands (registers and places in the frame left out, because the scheduler does not look at them), and
the answer goes into the text. *own*: the access gets a pointer variable of its own. *moved*: the statement with the earlier instruction goes in front. The new text stays only when it is nearer. A function with exception states has no such answer,
because `dop2_PreEncode` 10092050 does not schedule it. On first texts of six programs this step alone made 185 of 3,479 misses exact.

**77.2 The register allocator** (`model/ColorWhy.cs`; `NColor` 10066390, `NColPrioritizeCandidates` 10184d70, `NColDeterminePhysregAvail` 10069570). It takes the lives in one fixed order, and each takes the first register that is free for it. So the first life with a wrong register
names the decision: its place in the order, a register somebody else held, or a wish from a copy. The order depends on lengths and appearances, and those count every instruction of the list, also a copy that is joined afterwards.
Measured on the 384 of 8,000 random functions whose first text differs only in registers: another place in the order explains 122.

**77.3 Facts in front of the allocator that left no instruction** (`model/ListFacts.cs`; `NColFoldTooCheap` 16.26 and `NColProcessCandidateRegion` 16.35 of the reading notes). An address or a value whose uses can all take it is folded back and a copy is joined, but only after they
were counted. Kinds that are tried, each also the other way round: an address in a variable, a copy, a value that goes through a variable into an argument or an operation, one constant for several places, a load written again or kept, the order of the statements.
Measured on 59 functions of the same kind: 15 explained, each by one fact. The search over texts makes 51 of 60 of the same functions exact, so what the solver lacks are kinds of facts:
conversions that leave no instruction (probe: a 4-byte variable given to an 8-byte parameter changes the register of the load in front), results and parameter types of callees, struct copies, one variable used for two values.
**Not verified in the code yet:** which routine keeps the conversion's operand apart.

**77.4 Steps of the search for copies and addresses** (`rc/rcvars.cs`, off; `RC_VARS=1` switches them on). A source step for each fact of 77.3 that leaves no instruction: a use of an address as a variable of its own (`part`), a copy of a variable for one part of its uses (`copy`), a value written directly into its use
(`direct`), one constant for several places (`one`), an expression worked out once (`expr`), a result that goes through a second variable (`split`) or not (`join`). They change what `NColFoldTooCheap` 10066040 and the joining of copies find, and so the order in `NColPrioritizeCandidates` 10184d70.
Steered by the true list (`rc oracle`, needs the known source, a test only) `part`, `copy`, `direct` and `one` bring the list closer in 27 of 44 large functions and farther away in 8. In the real reader (46 open functions of 300 bytes and more): exact 1 before and after, differing rows 1,022 before and 1,027 after.
`expr`, `split` and `join` are not measured. Five times the search time makes 1 of 32 open functions exact: time is not what is missing.

**77.5 One routine switched off** (`scripts/ablate.cs`). For a known function the true source is compiled with one routine of the compiler switched off, the reader reads that machine code, and its text goes through the unchanged compiler. When the text is exact only without the routine, the reader has no way back
through that routine for this function. This ranks routines; it is never where a rule comes from. Of 414 known functions 225 are exact from the real bytes. Without one late pass: `Schedule` 100bf7e0 13 lost and 3 gained, `FgCodeMotion` 10048d90 12 and 1, `Peeps` 100805c0 10 and 0 (133 functions),
`LateGlobalOptimize` 1007bac0 3 and 0 (133 functions). So the reader's rules for these passes work, and what is lost is lost further up.

The 189 functions that are not exact, against 324 routines of chapters 05 to 20 (188 never change the code of these functions, 38 always stop the compiler). First text, no search. "Exact" = the text is exact only without the routine, "closer" = at least 30 % fewer differing rows:

| Routine | Changes the code of | Exact without it | Closer |
|---|---:|---:|---:|
| `FgDoLateFlowOpts` 100b3550 (equal block ends and beginnings are joined after register allocation) | 99 | 10 | 7 |
| `Vectorize_Finish` 1009b380 (contains `OptFuncExpr` 100a74b0: 4 and 6) | 147 | 6 | 6 |
| `ItfRemoveScopes` 100cc6d0 | 173 | 4 | 15 |
| `dop2_PreEncode` 10092050 (contains `Schedule` 100bf7e0: 3 and 13) | 181 | 4 | 16 |
| `LateGlobalOptimize` 1007bac0 (contains `SsaPeepIterations` 10076bf0: 3 and 8) | 164 | 3 | 13 |
| `AddrModes` 10062620 | 166 | 3 | 12 |
| `GrgIdentifyCandidates` 100de7e0 | 162 | 3 | 10 |
| `CmdIdentifyImmedCandidates` 10067bc0 | 160 | 3 | 9 |
| `GoptDeadStores` 1009cb80 | 131 | 3 | 5 |

36 of the 189 have at least one routine that is the answer alone. For the other 153 it takes more than one. Below `FgDoLateFlowOpts` (12 functions tested) `FgTryHeadMerge` 100b4540 is the answer for 2, `FgTryTailMerge` 100b6d60 and `FgCompareMerge` 100b4910 for 1 each.

## 78. What a program brings along itself (28 December 2026)

The reader was made on one program, and four things it needs were written down as addresses of that program. In every other program they were not found, so whole classes of functions could not become exact. They are now read from the program (`rc/rcpe.cs`).

**78.1 `throw`** (`rcpe.throwers`). `_CxxThrowException` is found by its symbol, by the import and the jumps to it, or, with the runtime library linked in, as the function that calls RaiseException with a copy of the record that holds the numbers 0xe06d7363 and 0x19930520. The pieces of a function with exception handling (cleanup and catch code) come from the program's own exception tables (`rceh.pieces`).

**78.2 Calls that never come back** (`rcfn.never`, `rcobj.dead`). RdrFunction 1014a5a0 puts the jump 0x54e (control cannot get here) behind a call when the function called is declared `__declspec(noreturn)` (symbol +0x20 bit 7), or when its body was compiled before and never returns (BottomUpInformation::get_ipIsNoReturn 101094d0; MscCheckNoReturn 10084fd0 sets it). Everything behind the call up to the next label is dead, also the destructors of the objects alive.
Backwards: the destructor of an object alive is missing behind a call, and no `ret` of the function called can be reached (its ways end in `throw`, in a runtime function the headers declare so, in another such function, or in a loop). Then the function is declared `__declspec(noreturn)` and the missing destructor is accepted. Both signs are needed: that a function never returns does not say that the compiler knew it at this call. Known from the routine read and from the bytes of functions with source (Boost: `boost::throw_exception`); 11 functions of Boost became exact, none was lost. Not read yet: whether the second way (body compiled before) also leaves the return value of the caller out.

**78.3 `/GS`** (`rcpe.guard`). The load configuration of a program names its security cookie; the function that starts with the compare against it is `__security_check_cookie`. A function that mixes the stack pointer into a value is compiled with `/GS`. 14 functions became exact (libfbxsdk 11, opengl32sw 3); the others with the check still have other differences.

**78.4 Names the compiler uses by itself** (`rcpe.runtime`). `__security_cookie`, `__security_check_cookie`, `__chkstk` (by its bytes) and the functions behind import jumps get their names for the comparison. Not covered: `memcpy`, `memset` and the like in a program with the runtime library linked in and no symbols.

**78.5 Two shifts that did not become one** (`rc/rclow.c.cs`, `shifted`). GoptSingleUseCopyProp 1010c770 moves a value with exactly one reader into
that reader, and there OptFoldShifts 1016f3a0 (from OptPeeps 100aca70) turns two shifts by constants into one operation and a mask: `(x >> 3) * 8` is
`x & -8`. It folds a left shift of a right shift for all counts, a multiplication of a right shift by k when 2^k divides the constant, and a right shift
of a left shift for unsigned values only (read in the routine; probe with nine forms). When the bytes still hold both shifts, the
inner value had several readers when the optimizer ran. The source wrote the outer shift again at each use (`n * 8` for the copy and for the end
pointer), and the common subexpressions made one value of them later. The lifter therefore puts the outer value back to all its readers when it has two or
more. One reader: left as it was. First texts of 1,500 functions per program (same functions before and after): opengl32sw +18, Ogre +8, Bullet +5,
Boost +3, FBX 0, Fallout 4 0; none lost.

**78.6 Assignments of 16-byte structs** (`rc/rclow.d.cs`, `blockmoves`, option `blk`; `rc/rclow.lives.cs`; `rc/rclow.cs`, `partition`). A struct of 16 bytes
is copied by one block move tuple. LoMBAssign 10045f80 turns it into a load and a store through a vector register, and LoIsXmmMbMove 100464e0 decides about
the alignment: both sides known to be aligned to 16 gives `movaps` for the load and `movdqa` for the store. A vector value of the source (`__m128`,
`__m128i`) never gives this mixed pair: its load and store are of one kind. So `movaps x,[p]` with `movdqa [q],x` as the only reader was one struct assignment,
and both places were declared aligned: the lifter prints a struct type with `__declspec(align(16))`, and gives objects of the frame and globals their alignment.
An argument passed by value, or a copy with one aligned side, shows `movups` for the load and `movaps` for the store (CgiGcpuMemcpyBlkMovAlignedXMMUnrollWorthIt 10153860);
`movaps` on both sides is a vector or a constant (RdrConstantVectorInitToIntrin 1004f200). When the copy of a struct ends on its own place in the frame, the source had two
variables whose lives do not meet: ComputeReachesAndAliases 101ca080 gave both the same place. The lifter makes two of them; the second gets a scope of its own only when all its
uses stand in the block of the copy. Probe: struct copies c1 to c8 (aligned, not aligned, by value, chained). First texts of 1,500 functions per program: opengl32sw 630 -> 644, Bullet
703 -> 714, Boost 787 -> 792, Ogre, FBX and Fallout 4 the same, none lost. Tried without gain: a load the scheduler separated from its store by another store (put together at the
store: 1 lost, 10 further away; at the load: 0 new, 8 further away). Open: three functions of opengl32sw whose second variable is used behind its scope.

**78.7 Two counters with one start value** (`rc/rclow.cs`, `sunk` with `twolives`, option `sink2`; adds to 44.3). FgTryHeadMerge 100b4540 moves what both arms of a branch begin
with in front of the compare. `mov r8d, 0` above the branch can then come from one variable set above it, or from two loops, one in each arm, that both start at 0. The bytes decide when the
two lives never meet again and the register is changed in both (`r = r op ..`): two loops with their own start values. The difference is not in the moved instruction, it
is in the register allocator (one long life over the branch against two short ones; which step of it chooses differently was not traced). Constants in a register count as
constants (`mov r8d, esi` with esi = 0), and `or r, -1` starts a new life. First texts: 400 functions of Fallout 4 with 400 to 2,000 bytes 18 -> 29 exact; the six samples of 1,500 functions +3; none lost.
Probe: the function with both texts, `rc passtext ADDR` shows the pass that joins the two (`dop2_FinalFlowOpts`, FgDoLateFlowOpts).

**78.8 Shared ends** (`rc/rcalt.ends.cs` `unmerged`, option `ends`: `1` default, `0` off, `all` without the proof, `same`, `fold`)
- *Compiler:* `FgTryTailMerge` 100b6d60 joins the end of an arm with the end of the way that falls into its target (at most 30 tuples, any order the dependences allow, no smallest length), `FgDoCommonTailMerge` 100b4e10 the ends of two jumps to one label,
  `FgDoCommonHeadMerge` 10177ff0 what that one refuses for its length. All run behind the register allocator, so each copy had its own lives there. A loop is never in a joined end: its back jump has a target of its own (`FgMdInstrsMatch` 100b53a0).
- *In the text:* the lifter prints the joined code once and reaches it with `goto`. Of 371 larger functions (400 to 2,000 bytes) that were not exact, 135 had a `goto`.
- *A `goto` alone is no proof.* An early `return` of an expanded function gives the same jump, and then the statements stood there once. Copies at every `goto`: 2 new, 4 lost, 28 closer, 59 further.
- *Proof:* two or more values, each made on two or more ways in front of the shared statements, are read by them alone: arguments already in their registers, addresses each copy had for itself. One such value is the result of `?:` or of an expanded function with
  several returns (12 closer, 17 further with one). With two: 8 closer, 0 lost, 1 further. Not proven by a probe: that no source without copies hands two values over this way.
- *Rule:* the shared statements are written at the `goto` (at most 16, no loop, no label); variables that live in them only get new names; `if (c) goto E; rest E:` becomes `if (!c) { rest }`; a jump out of a loop over statements that stand in front of it as well,
  or over a test its own condition decides, becomes `break`. Without a proven copy the text stays as it was: writing jumps as blocks changes nothing for the compiler (400 functions: 0 closer).

**78.9 Start values of both arms, and where they stand** (`rclow.sunk` / `twolives`, option `sink2`: `front` = in front of the address)
- `or r,-1` is a start value as well (constant -1).
- *Order:* an expanded member function sets its object's address first, then its variables. `FgTryHeadMerge` 100b4540 takes the constants out above the compare in any order the dependences allow, so the bytes do not show the order directly. The register does:
  `NColPrioritizeCandidates` 10184d70 (step 3a, `NColAddRegPrefRange` 101850c0) reserves the argument register for 15 instructions behind the copy of a parameter. In 0x140468100 an index that starts inside this window gets `r8d`, one instruction later `edx`, as in the program.
- *Rule:* the start values stand behind the `lea` instructions at the head of the arm. It is the natural order, chosen everywhere; the window proves it only where an argument register is involved.

**78.10 Widths** (`rclow.squeezed`, `rclow.widefields`, option `wfld`)
- `SzoResizeCmp` 10142bc0: `==` and `!=` count as unsigned relations (`SzoUnsignedCC` 101aa370), so 8 known bits are enough for signed operands too (the rule asked for 7).
- A value in a variable of its own that only this compare reads is cut to a byte in the lifter's list: it gets the width of its operation back.
- `mov eax,[m]; and al,K; cmp al,P`, P = 0 or a single bit that is not K: the `and` was cut (`SmdResizeWorthIt` 10142330), the load was not: the place has 4 bytes.
- `mov eax,[m]; shr rax,n` (`sar`, `bt rax,n`) with only bits below 32 read: the place has 8 bytes. The size pass reads a memory operand narrower, but never cuts an 8-byte shift to 4. A 4-byte place that was widened gives `shr eax,n` (probes: 13 spellings with a 4-byte and 13 with an 8-byte field).

**78.11 Constants, stores and frame places** (`rc/rclow.c.cs`, `rclow.b.cs`, `rclow.g.cs`, `rcvar.cs`)
- `fsplit` (`unmerge`): `mov word [S],imm16`, or a constant store at a place that is not aligned for its size, was two neighbouring stores. `PpSsaCombineStores` 1007de40 joins them; `PpSsaIsCandidateStore` 1007e6b0 takes a constant of less than 8 bytes, `PpSsaAreMemsCompatible` 1007db50 wants
  the same variable, or the same address with a distance below the size. The frame is no exception, the reader had left it out.
- `tagst` (`cleartag`): `xor r,r; mov byte [argument],r8` is an empty object `Tag()` handed over by value. `T()` is a memset; `CgiSetupXVal` 1014d300 makes a register for its value (low byte 0: `xor`), `CgiUnrollBlockIntrin` 10151a10 stores its parts. A plain byte 0 stays an immediate.
- `zfar`, `zpart` (`zerolife`, `halves`, `inpart`): the zero register followed over the whole function. `CmdIdentifyImmedCandidates` 10067bc0 (for speed: no constant of an instruction below 4 bytes) wants two users; the second can be hidden in an 8-byte store that was joined from two.
  Not verified in the code: which routine lets byte stores follow the register, and why one use inside a loop is enough.
- `set1` (`splatted`): a dead `movss a,b` between registers is the first step of `_mm_set1_ps`. `MscIsTupCopy` 10067fe0 calls `movss` / `movsd` a copy only when the instruction's type is below 16 bytes, so `PpSsaRegCopy` 10074ed0 leaves this one.
- `armc` (`armcells`): a value stored in a cell on both ways and read through the cell's address = one variable for each way and a pointer. `StackPack::colorElemental` 10052ec0 gives both one place, `FgTryTailMerge` 100b6d60 joins the two `lea`.

**78.12 Objects with a destructor in programs without debug files** (`rc/rcobj.cs`, `rcscope.cs`, `rcdtor.cs`, `rcext.cs`; switches `RCOBJ_name=0`)
- `leaf`: the length of a function without an unwind record comes from its code (x64 convention: it neither moves the stack pointer nor calls). `dthis`: a destructor that is one jump hands `this` on.
- `share`: two temporaries whose scopes do not overlap have one cell (`colorElemental` 10052ec0: the last colour without a conflict and at least half as big): each state gets an object of its own.
- `newhome`: the pointer of a `new` expression can lie in the home cell of a parameter (`StackPack::ColorStackElements` 100e1b40 offers these first). `ordinary`: one cell for the pointer = operator new and delete of the class with one argument, two cells = the placement form. The number of cells is
  decided in the front end, that routine was not looked up.
- `nofield`: an object of a class without fields; only the cleanup code touches its place. `placeagain`: `this + C` is written at each use (`HshFindEntry` 100a1f20 makes one value of equal sums; no probe).
- `dots`: a function with `...` stores every argument register behind the last named one into its home cell (`MdmGenProlog` 10092c80) and has no free home cells (`MdmInitParamShadowUsage` 1008f910).

**78.13 Arithmetic, addresses, conditions** (`rc/rclow.c.cs`, `rclow.d.cs`, `rclow.cs`)
- `scl` (`indexes`): `lea r,[x*8]` that stays a value was made by common subexpressions: `BuildAddr` 10062950 writes a product by 2, 4, 8 as a shift when it is copied into a variable, and as `lea` when its result is used in an address. The index is written at each reader.
- `one` (`stepped2`): `x += a++; x &= m` is one variable changed twice; a second variable adds copies, which lowers the priorities across them (`NColPrioritizeCandidates` 10184d70).
- `cast` (`casts`): `add r,-C` behind a null test is a conversion to a derived class: a variable minus a constant into another variable is `lea`, into itself `sub` (`BuildAddr`).
- `near` (`nearby`): `jne; lea r,[h+d]` is `mov r,K`: `MscClean` 1013fa90 knows the compared register behind the jump. `bad` (`outward`): `FgCodeMotion` 10048d90 takes a piece that calls a function that never returns to the end, behind register allocation: it stands at its test again. The bytes leave
  the other form open: this is a default, not a proof. `btw` (`between`), `swp` (`swapped`): places of an address calculation the scheduler leaves alone (`Schedule` 100bf7e0; for `swp` the way through it was not followed).
- `abs` (`absolute`): `cdq; xor; sub` is `abs` (`CgiAbs` 101ad480, from `MscQuestionToAbs` 1018ed30 too); a shift written out stays `sar`. `mask` (`maskset`): `cmp; ja; bt mask,r` is a chain of equality tests or a small `switch` (`BtCodeGen` 10043d60, third form).
- `cjoin` (`copyjoin`): a test of two variables at the end of one arm, whose equal way the other arms enter without a test, stood behind the join: `GoptConstantFoldCompareBlk` 101119f0 answers it for the ways where it is known, `GoptRedirectConstantCompareJump` 10162520 leads them past it.
- `adr` (`lateaddress`): an address computed beside a load of the same place and read only later: `GoptCommonSubExpression` 101565b0 kept the first value; the source has it where it is read. `jst` (`joinstore`): one store behind the join instead of one in each arm; the routine that copies it was not found.

**78.14 Loops of expanded containers** (`rc/rcloop.b.cs`)
- `lp_nega`, `lp_twin`: `neg r; add` / `sub` beside a stepped address: `LoptGetCommonBase` 10159c60 makes one stepped value of two and keeps the difference of their starts. The other address is `X + i * S`; the start of the index drops out of the difference.
- `lp_far` (`raised`, `widelimit`): a counter whose start stands in front of the guard (`v > 0` there, `v != 0` in the loop) is the pass's (`LoptCountedLoop` 10157900), its 8-byte limit was widened by `LurHoistConverts` 10049d40. `elem` (`elements`): an element copied whole is one struct assignment
  (`LoMBAssign` 10045f80); member by member every address would be a candidate of its own.
- `walk` (`walked`): `v = *p; while (..) { p = v; v = *v; }` is `while (.. *p ..) p = *p`: `SsaGoptPartial` 1008eb30 / `SsaPotentialPRE` 1008ee20 keep the load of the turn before.
- `diamonds` (`rcjoin.cs`): `lea r9,[A]; jne J; lea r9,[B]; J: call` holds a call in each arm; with one call it would be a `cmov` (`QuesTryCMovPattern` 100468b0).
- Read, not wired: `BtCheckBlock` 10102e80 takes a block into a bit test only when its exits lead to later blocks, so a `do .. while (c == 1 || ..)` never becomes one.

**78.15 Found by the check on fresh samples** (`rc/rcvar.cs` `zeroput`, `rcalt.cs` `parse`, `rcread.cs` `opens`, `rcbatch.cs` `closed`)
- `T()` of 4 or 8 bytes handed over on the stack (78.11) was read from "one store uses this zero register". `CmdIdentifyImmedCandidates` 10067bc0 walks over the instructions of the whole function, so a zero stored on another way is the second user as well, and a plain 0 stands in a register then.
  The rule now asks for zeros of 4 or 8 bytes out of a scratch register anywhere in the function.
  One byte: `CleanSsaMdSubstConst` 1013f7e0 reads a constant of any size from a register that is known to hold it, so a plain byte 0 takes the register when two wide zeros, or an argument of the call itself, have put it there; `T()` keeps a register of its own then
  (probe: one to four wide zeros next to `(u1)0` and next to `T()`).
- `rcil2c.scoped` writes a cell with a life of its own as `{ B16 v15;` on one line. The parser of the text steps, the block test of the reader and two more places counted only lines that end in a bracket: every step that rewrote such a text dropped a closing bracket. All of them ask `rcread.opens` now.
- A text whose brackets do not close is compiled alone: in a batch it spoiled every text behind it.

**78.16 Objects, second round** (`rc/rcobj.cs`, `rcobj.virt.cs`, `rcscope.cs`, `rcdtor.cs`, `rceh.cs`; every rule has a switch `RCOBJ_name=0`)
- **Virtual bases** (`vbase`, `virtuals`, `virtualbase`; `ConstructorPrologProcessor::InitializeVirtualBases`, front end 1013e400). The front end adds a last `int` parameter (is this the constructor of the complete object). Under it: pointer to the table of virtual bases, the virtual
  base built, a state, one bit of a flag. The clean-up piece tests and clears that bit and destroys `this + n`. None of it is written: `struct T : A, virtual V`. A state without an action inside it is the place of the same base in a class around which this one lies. Open: a temporary built in front of it.
- **Local statics** (`static`): `if (!(guard & bit)) { guard |= bit; build; atexit(f); }` in a state whose piece clears the bit = `static T x(..);`. Names only the compiler gives (`$S1`, `??__F`) are bound to an address at their first use and then have to stay with it (`rccoff.Obj.bound`).
- **A shared first part** (`based`, `copied`, `through`, `basedt`; `BuildArgMap` 100b9e10, `ExamineInlinee` 100bb180, `MdmAdjustRegParams` 1015d430). A variable handed to an expanded function takes the parameter's place, an expression gets a variable. So a part at offset 0 whose clean-up reads the
  cell of the object around it is a base class; when the address is stored a second time it is a member with a `this` of its own.
- **The flag of a returned object** (`zero`, `unthrown`): cleared and never set = nothing behind the place where the result is built can throw. `return C(T(x));` with `~T() throw()`. The cell stands above an argument area of a multiple of 16 (`MdmEstimateFrameInfo` 1006b900, `MdmCalculateFrameInfo` 1006c4c0).
  A cleared cell inside a larger object is a member of it.
- **A surviving object** (`outlive`, `scoped`; `NumOPDTORACTION` 100983e0, `ehstate_push` 10098370): `T s = f(U(..));` takes the object and the dying temporary from the list and puts a copy with a new number on it. The state behind the temporary's, with the same parent, is the same object.
- Unused parameters come from all cells the clean-up code uses (`MdmInitParamShadowUsage` 1008f910, `MdmAddDummyParams` 1008fb20, `ColorStackElements` 100e1b40). Tests with calls behind `&&` / `||` are nested tests in a destructor (`RdrShortCircuit` 1008bca0). Exit functions of global objects (`globe`).

**78.17 Pointer conversions between classes** (`rc/rcalt.conv.cs`, option `conv`). `p ? p + k : 0` is what the front end makes of a conversion to a base at offset k (back: `p - k`). `RdrQuestionOp` 10112720 gives a select there, and the value gets no variable (`GoptCanCopyValue` 1010f280). The text
uses `static_cast`. Read once: at the place of the reader, except behind `&&`, `||` or `?`, where it would be made later. Read more often: a variable set by the cast.

**78.18 Arguments and their types** (`rc/rcsig.cs`, `rcdec.cs`, `rcfn.cs`, `rclow.b.cs`, `rcpe.cs`)
- An imported C++ function tells its parameters and its result in the decorated name (`named`). Imports the library declares `noreturn` get it in the prototype (`vanishes`; `RdrFunction` 1014a5a0: liveness and homes change).
- An argument register that is written before a call and read by something else too can be the function's own value (`xkeep`; `NColDeterminePhysregAvail` 10069570). Not when that reader is the `lea r, [r + k]` that makes a second constant out of the first, with `mov r, imm` or `xor r, r`.
- `movsxd` whose value has a reader of 4 bytes and one of 8: a 4-byte variable (`sx4`, axis; `PpSsaSignZeroExtendProp` 100816e0 moves the extension to the definition, a register move included). A compare of 8 bytes with a constant is the compiler's own (count of an unrolled loop). A compare of two extended values speaks for 4-byte variables that the loop optimizer widened.
- A scalar float of unknown width: the kind follows whole copies from `xorps` and from the value of the function (`fcopy`; not verified in the code).

**78.19 Barriers and arithmetic** (`rc/rclow.c.cs`, `rcvar.cs`)
- `GoptSingleUseCopyProp` 1010c770 does not move a value over a mark of an exception state, so two operations that would have become one stay two (`walled`). `PpSsaShl` 1019a890 turns a pair of shifts into a mask, which then is an element count (`counts`).
- Divisions behind address sums and with further terms (`divs`; `MsSignedDivide`, `MsUnsignedDivide`). Float constants kept out of a register (`fimm`; `GrgAvoidFpConstantLoads` 1016ad10, `CmdIdentifyImmedCandidates` 10067bc0). `add rsp` or `lea rsp` at the end (`epi11`; `MdmGenEpilog` 100af9f0,
  `MdmWillSaveEpilogBytes` 101a0b20).

## 79. Decisions that show directly in the bytes (29 December 2026)

Found by asking which instruction stands only on one side, then read in the compiler. Test sets only rank what to read.

**79.1 One variable or two, corrected** (`rc/rclow.b.cs`, `updated`, option `inpl`; corrects 40.1). For `add`, `imul`, `and`, `or`, `xor` with a computed or loaded operand the bytes DO show it. The optimizer puts the computed operand
in front of a plain variable (`OptFuncExpr`, `OptRebuildTuples`), and the two-operand form works in the register of the first one, so `z = x + (y << 3)` ends in the register of the shift. Only `Opeq` 1004dde0 / `opeq_tuple` 1004de80, which make
`V = V op rest` of an assignment whose target stands among the operands, end in the register of the plain variable: `x += y << 3`. Not for loads folded into the instruction, sums of address form, signed divisions and floats.
The same for a value handed over by `mov rax, R; ret`: a value of its own would have been worked out in `rax` (`NColCombineLifetimes 101475b0`), so its variable lives longer.

**79.2 Copied ends** (`rc/rclow.b.cs`, `uncopy`, option `uncopy`: `0` off, `all` without the proof). The second part of `FgCodeMotion` 10048d90 puts the code behind a label, up to the next return or jump and at most 20 bytes, in the place of
every `jmp` there. Two equal ends are such copies when one of them works with a register that holds a known constant on its way: in an end of its own the optimizer would have folded it. A plain copy of such a register into another one proves nothing: `CleanSsaMdSubstConst` 1013f7e0 makes it from the constant after the optimizer. Without any proof: 9 more exact, 21 lost.

**79.3 A widened value with two readers** (`rc/rclow.b.cs`, `wide48`, option `w48`). A compare of a widened value with a constant takes the narrow value (`OptFuncExpr`, run on each tree by `Vectorize_Finish` 1009b380) once `GoptSingleUseCopyProp`
1010c770 has put the widening into it, which happens only for a value with one reader. `cdqe; test rax, rax` therefore reads a variable of 8 bytes.

**79.4 Order of the argument set-up** (`rc/rcszo.cs`, `setup`, `second`, `latecall`, option `lateb`). `dop2_PreEncode` 10092050 does not schedule a function with exception states, so its bytes stand in the order of the list. `LoProcessArgs`
first sets the arguments that have to be worked out, then, from the last to the first, plain variables, constants, addresses of variables and plain places in memory. A `movzx` or `movsx` from memory in the second part is a parameter of 1 or 2 bytes;
`mov r, rax` behind a later argument's constant shows that the call result stood in a variable.

**79.5 An object of an empty class nobody has set** (`rc/rcvar.cs`, `rawtag`, option `tagu`; printed as `tgu()`). The library's tag functions (`Tag t; return t;`) hand over a class value that was never written. Aggregates are no register
candidates, so its byte is read from its place: `movzx eax, byte [home]` with no store there. A plain variable without a value is not read at all. The place is often a home place (18.3), also one that a parameter of a class type uses; then the
parameter's own store at the entry stays. Probes: a tag made by `Tag()` is `xor eax, eax; movzx r, al` instead. Which routine lets the two share a place: not verified in the code.

**79.6 A value set several times by copies of itself** (`rc/rclow.b.cs`, `reloaded`, option `reld`). `NColSpillGlobreg` 10186460 (with `NColAddGlobregLoadStores`, `NColSpillGlobregInInstr` 10186680) keeps a value in memory and reads it
back in front of its uses: `mov [rsp+8], rcx; ..; mov rcx, [rsp+90h]`. A variable whose every definition is a copy of one and the same value is that value. The value has to be a parameter or a definition outside of all loops. (`uncopy`, `w48` and `reld` = `0` are variants the search tries where the rule was used.)

**79.7 Parameters of a class type** (search steps `class parameter aN`, `copy of parameter aN`, `rc/rcread.cs`). The value of such a parameter stays a part of an aggregate in memory. A store through a pointer that was itself loaded may reach it
(probe em6: the same function with an 8-byte integer keeps the value in its register), so it is read again. Of 8,635 sampled functions 98 store a parameter in its home place and read it back; 79 of them were not exact before these steps.

**79.8 C runtime functions** (`rc/rccrt.cs`, switch `RC_CRT=0`). Declarations of the functions a program imports by plain name: number and width of the arguments, result, `...`. A call or jump to an import with a known signature also reads the argument registers nothing has set, so they are parameters of the function itself (`rcsig.live_in`).

**79.9 Library code with its own command line** (`rc/rcbench.cs`, `sized`, switch `RC_SIZED=0`; `rc/rcfn.cs`). A library linked into a program can be optimized for size (/O1) while the program is optimized for speed. The function shows it:

| in the bytes | mode | routine |
|---|---|---|
| `and [m], 0`, `or [m], -1` of 2 to 8 bytes: a plain store of 0 or -1 | size | `PpSsaMovZero` 10076230, `PpSsaMovMinusOne` 100762b0 |
| `mov [m], 0` of 2 to 8 bytes where nothing reads the flags behind it | speed | the same |
| a start that is no multiple of 16 | size (alignment 4) | `GetSegmentAlign` 1011cbf0 |
| four filler bytes or more in front of the start | speed (alignment 16); weaker, because assembler code in front can end with filler | the same |

A function that shows nothing, or only the filler, takes the mode of the nearest functions that do, when both sides agree: an object file has one command line, and the linker keeps its functions together (this last step is about the linker, not verified in the compiler's code).

**79.10 Arguments the called function ignores** (`rc/rclow.b.cs`, `arity`, `scanned`, option `ign`). The body of a called function tells which argument registers it reads, not how many parameters it has. A register the caller fills and nobody else reads is an
argument all the same: `GdfRemoveDeadStores` 1009ea20 leaves no such write. The register has to be filled by a plain move and not read by any instruction on any way (`rep stos`, `mul` and a `cmov` that became an expression leave values nobody seems to read).

**79.11 Tools.** `rc onestep NAME OUT` applies every single step of the search alone to the first texts of a sample and counts which kind makes how many functions exact: a ranking of the decisions the first text gets wrong.
`rc asm list=FILE` prints the instructions of many functions.

## 80. Exception states the text left out, and forms the search does not reach (29 December 2026)

First texts of 24,449 functions of six programs: 9,114 misses fall into 6,657 different forms of difference. 506 of the misses are functions whose exception table has states the reader's text did not write (`rcobj.raised` gave up and printed the
function without them). Every switch below is an option of the environment `RCOBJ_name=0` unless another one is named.

**80.1 A state without a call in its region** (`rcobj.haunt`, `still`). `EhSyncWalk` 10097d20 marks every state that is open at a call that may throw, `EhSyncCleanDtor` 10098b90 takes the unmarked ones out of the tables. Both belong to
`EhSynchronousCleanup` 100996c0, which `dop2_InitialOptsAndSetup` 100961b0 runs behind the inliner and in front of every folding of constants. So a state in the tables whose statements hold no call did hold one, in a branch that was folded away later
(`if (alloc != other.alloc) clear(); else swap(..);`). The text gets such a branch at the start of the region: a condition that only the inliner makes constant. An empty inline function does not keep the state.

**80.2 A call that never returns** (`rcfn.stops`, `undone`, switches `RC_STOPS`, `RC_UNDONE`). `RdrFunction` 1014a5a0 puts the jump 0x54e behind a call to a function known not to return, and nothing flows from there. Two traces in the caller: a register
every call destroys is read behind the join as if the call were not there; or a state with an object ends right behind the call although its destructor is missing. `rcsig.live_in` joins the ways (`RC_WAYS`).

**80.3 Which statements belong to the object**
- `fifth`: a parameter from the fifth on is stored by the caller, so no store at the entry shows it (cells from 40 on).
- `based`: the call of the base's constructor in front of the store of the class's own table is a part of the constructor.
- `past`: blocks that do not use the object may stand between its construction and its first use.
- `placed`: `new (place) C(..)` whose class has an operator delete with the place. The cleanup code works the place out again from the variables of the source, which stay in memory for it; the text writes the place inside the new expression.
- `inner`: an object declared at the head of a block gets a block of its own.
- `newz`: `v = 0; .. if (p) v = C(p, ..);` is `v = new C(..)`: value numbering made one value of the two zeros.

**80.4 The destructor in the main path** (`asis`, `qualified`). The cleanup code calls the destructor as a function of its own; the main path has it expanded, and `InlineCandidate` (ch. 04) decides at each place anew which calls inside are expanded as well.
So the two copies need not look alike. When the function's body does not fit the main path, the destructor is written as it stands there. `p->~T()` goes through the scalar deleting destructor with the flag 0, which is not `__forceinline` and is only
expanded while it is small; `p->T::~T()` calls the destructor itself (front end, not verified in the code; probes d0, d1: 38 rows and 0).

**80.5 Values that cross the end of an expanded body** (`reread`, `wanted`). `VNF_AvailableMemory` takes a stored value for the load of the member. So a value the constructor worked out and the code behind it uses is read from the member again, or set again when it is a constant.

**80.6 Alignment of a nameless object** (`rclow.frames`, `RC_EHAL`). A declared variable has the alignment of the size table (`getsym` 10123ee0, `MdmSizeBasedAlignment` 10197f60, see 68.1), a temporary (`do_allotemp` 10116630) the one of its type.

**80.7 A volatile place that is updated** (`rclow.volup`, option `vup`). `v += x` on a volatile place and the read of its value behind it: `opeq_tuple` 1004de80 keeps the operation in memory, `RdrOpEq` 1008c590 writes the address twice, and the value is
loaded again. For a place that is not volatile the operation stays in the register. Probe fC_vol1.

**80.8 `x = x + y` of two variables** (`rclow.summed`, option `sumv`). `Opeq` 1004dde0 makes a two-operand sum when the target stands among the operands; a sum of two variables into a third has three operands up to the allocator and comes out as `lea`.
So `add x, y` where x is one of several values of its variable says that the variable is x itself.

**80.9 Order of two copies** (`rclow.loadfirst`, `placefirst`, option `ldf`). With `load A; load B; store B; store A`, `SchSelectInstrs` 100e5600 takes of two instructions with one weight the one that stands first in the list; a store is ready only behind
its load (`SchAddToReadyList` 100e5ea0). So the loads show the order of the statements. For an address (`lea`) the register shows it (`NColDeterminePhysregAvail` 10069570 takes the first free one).

**80.10 A returned pointer that is no hidden result** (`rclow.waited`, option `slw`). `WpaIsRestrictByDesignParam` 101976c0 makes the hidden place of a returned object unaliased (and `this` of a constructor, behind a flag of the command line). A store
through it depends on no other access (`DagBuildGraph` 100e29e0). A store that was ready and still waited for one goes through a plain pointer.

**80.11 A variable that is a class with one member** (`rclow.ranked`, option `rko`). `NColPrioritizeCandidates` 10184d70 puts lives of a type class outside 1..4 (floats, aggregates) into a list of its own, served before the whole numbers, and each life takes the The rule is an inference, not a proof: `rcread.lifted` offers the text without it as a choice of its own (`rko` = 0).
first register of `NColMdGetPrefRegOrder` 1009e500 that is free over all of it. Whole numbers follow, lives inside one block first, then those over several blocks; in functions with loops `NColMdAdjustPriority` 10185150 puts the best of the second
group in front when its priority is more than 16 times the best of the first. So a life that holds an earlier register than another one, although as a whole number it would have been served later, belongs to an aggregate. The priorities are worked out from the bytes (blocks, loops, pressure), so they are estimates: the rule asks for a factor of 2 between two lives of several
blocks. That factor was found by trying, it is not a condition of the compiler.

**80.12 Conditional moves and shared zeros** (`rclow.oftwo`, option `cond`; `sharedzero`, option `zshare`). A `cmov` between two addresses of the frame was a `?:` with two objects as results: of two cells with the same size and number of references,
`ColorStackElements` 100e1b40 places the one it met first in front. A conditional move with a constant arm and its own test behind it was one expression; with a branch, `GoptConstantFoldCompareBlk` 101119f0 would have sent the constant arm past the test.
A zero in `ecx` where `eax` was free is one value with a zero of another block (`NColDeterminePhysregAvail`); the operand of a memset (`CgiMemset` 10153e30) is a value of its own.

**80.13 `x & K | C`** (`rcread.masked`, option `pmask`). `OptPushCstMask` 1016fa40 hands the inverse of C down to the constant under the `&`: the bits C covers are cleared in K, or all set when that gives the smaller number (a negative K). A negative K in the
bytes without the bits of C was therefore no operand of the `|` when the step ran: the masked value stood in a variable of its own. A positive K without them says nothing.

**80.14 Code the source wrote several times** (`rc/rcalt.guard.cs`, search steps `guard`, `guards`, `an arm for each test`). `FgDoCommonTailMerge` 100b4e10 and `FgTryTailMerge` 100b6d60 join equal blocks behind the register allocator. The allocator still
counted every copy: `NColAddRegPrefRange` 101850c0 keeps the register of a parameter or call result free for 15 tuples behind the copy out of it.

**80.15 Copies whose source still holds the value** (`rc/rclow.copy.cs`). `nullcopy` (option `nulc`): a second `mov rbx, rax` behind `test rax, rax; je` was the constant 0 (`CleanSsaMdSubstConst` 1013f7e0 reads a constant from a register known to hold it).
`copylate` (`cpyo`): a store that uses the copy as its base while the source still holds the value stood behind the next write of the source, else `PpSsaRegCopy` 10074ed0 had put the source there (`PpSsaMdRegCopySubstWorthIt` 100755c0 compares the lengths).

**80.16 Class parameters the bytes show** (`rc/rcread.iter.cs`, option `tagi`; `rclow.cells`, option `cells`). A home place that holds an unset tag's byte (79.5) and the parameter itself: `MdmFlagUnsafeForStackPackParams` 10072750 allows the shared place only when
the parameter is read plainly, so it was copied, and its store stays only for an aggregate. Several stores of a register into its parameter's home place without a read are assignments to a parameter of a class type (which routine keeps them: not verified in the code).

**80.17 Loops that are never entered** (`rclow.pads`, `rcread.deadloop`, option `pads`). Only a label with the mark "head of a loop" is padded to 16 (`EncLengthenBranches` 1011b560); `LgFindLoops` 10072360 gives it to the target of a way back, and
`FgCoalesceLabelGroup` 100b2b10 keeps it. A padded label without a way back had one (which pass takes the loop away: not verified in the code).

**80.18 Small ones.** `mov r32, 0FFFFFFFFh` with no reader of the flags behind it is the 8-byte constant 0xffffffff, a 4-byte one would be `or r, -1` (`PpSsaMovMinusOne` 100762b0; option `umax`). `add eax, imm32` in its short form lost its sign in the
disassembler, which hid range tests from `rclow.ranges` (`GoptRangeCmpFold` 10155b40; option `rgax`). A two-address operation on an argument register is worked out in the variable's own register (`NColSubsumption` 1009ab40), so it says nothing about a further
argument (option `inpa`). `strcmp` against 0, expanded in place, is one loop over the distance of the two pointers (`CgiStringCompare` 1014ff60; switch `RC_strcmp`). The scope of an object reaches over the last use of a value loaded from it (option
`ends1`; `ComputeReachesAndAliases` 101ca080; which routine puts the cell in the place of the register: not verified in the code).

**80.19 Tools.** `rc places NAME OUT ..` tells which step of the search makes which place of a first text right. `rc first @FILE SEED OUT` takes the functions of a list.

**80.20 Later the same day.** Arrays of objects built and destroyed through `__ehvec_ctor` / `__ehvec_dtor` are written as one object whose destructor has fixed arguments (`rcobj.array.cs`, option `RCOBJ_array`; 8 of the first 11 exact). A cleanup piece that adds a constant to the address of a frame object destroys the object at that place (`inobj`). `reread` (80.5) also holds for the copy of a parameter. A start value handed to the constructor by address belongs to the call (`starts`). `still` (80.1) leaves the region of a `try` alone. A class handed over by value, destroyed by the callee (`rcobj.value.cs`, `RCOBJ_byval=1`), is written but **not measured** and off.

## 81. Variables without a name: the way back of the inliner (29 December 2026)

**81.1 Where the compiler asks.** The front-end record of a local variable says whether it has a name (+4). Asked by `GoptCanCopyValue` 1010f280 and `GoptCopyPropagation` 1005aca0 (a value is put in the place of a copy without a name, a named one can stay), by the numbering of places for the alias test (all nameless ones share one number), and when stores are removed. Read; checked with the model: copying only this fact from the true first list into the list of the printed text gives the bytes in 5 of 11 functions, together with others in 8.

**81.2 Who makes them.** `ActualsToFormals` 10060930 with `newname` 100a5c30: a parameter of an expanded function that is not replaced by its argument. `ExamineInlinee` 100bb180 and `BuildArgMap` 100b9e10 decide that: a calculated value or a value from memory that is read a second time becomes a variable, a plain variable, a constant or the address of a variable goes into its places. `do_allotemp` 10116630: temporaries of the front end.

**81.3 The writer** (`rc/rcname.cs`, switch `RC_name=1`, off). `marked`: the printer of a true list marks the nameless variables it could not make a helper function for (`register`, a word this compiler ignores). `expand`, at the moment a text is compiled: the statements from behind the setting to the last reading become a `__forceinline` function with the variable as parameter; what the statements write goes in by reference. Refused: jumps out of the stretch, a `return` inside, `case` marks. Measured on 94 known functions from 300 bytes on: exact from the true first list 60 instead of 56, none lost.

**81.4 Not decidable from the bytes so far.** In lists the reader makes, most of these variables are gone. Marking every address that is set once and read twice loses 3 of 800 larger functions and gains none (`mark`); as a step of the search (`RC_nameless=1`) it repairs one more place of 310. Both off.

## 82. Vector code (29 December)

Measured first: of the 788 different functions of 400 to 2,000 bytes in the two big sets, 99 compute with packed vectors, and none of them was exact.

**82.1 Comparisons of whole vectors** (option `vcmp`, `Lift.fcmp`, `rclow.condition`). A relation of two floats is always `comis`, `==` and `!=` are always `ucomis` (LoCmp 101860b0, which may also exchange the operands).
The intrinsics `_mm_comi.._ss` and `_mm_ucomi.._ss` keep the instruction of their name and the order of their operands, and CgiXmmCmpPeep 101a93e0 lets the jump or the choice behind them read the flags directly, inverted for `!`.
So `ucomis` with ja, jae, jb, jbe (or cmov, set) and `comis` with je, jne can only be the intrinsic. Compiled with all twelve intrinsics as value, condition and negated condition; the 60 probes of this routine that failed before are exact.
`comis` with an order relation and `ucomis` with equality stay open: both sources give them (not separated yet).

**82.2 A constant in the frame that is read as a float** (option `punc`, `Lift.puns`). `mov dword [x],imm` with `movss r,[x]`: GrgIdentifyCandidates 100de7e0 asks for every operand on its own whether it can live in a register, an integer written and a float
read are two candidates and meet in memory. The source is a union or `(float*)&i`; a float constant gives `movss` twice instead. It is no spill: a constant is loaded from the pool again. Before this rule the constant was converted as a number, which gave a wrong value.

**82.3 One float in all four places** (option `ld1`, `Lift.vectors`). `_mm_set_ps1(literal)` is folded to a constant of 16 bytes; `movss t,[literal]; shufps t,t,0` is `_mm_load_ps1(&x)` with a known x. The statement stands where the load does: SchSelectInstrs 100e5600
takes the first of the list among equals, a load is free from the beginning, the shuffle waits for it.

**82.4 Results as statements** (axis `vst` of the search, `Lift.fold`). GoptSingleUseCopyProp 1010c770 puts only plain copies into their reader; what an intrinsic makes is marked as never to be moved. So `t = f(a, b); g(t, c)` and `g(f(a, b), c)` stay two forms
and give two orders. Values: nested, results as statements in the order of the bytes, loads too. On the big sets statements bring 11 functions nearer (up to 71 rows) and 13 further, one exact one is lost: a choice, no rule. What separates them is not known yet.

**82.5 Without effect:** `((T*)p)[i]` for `*(T*)((s8)p + i*K)` (0 of 800 functions change; a wrong index on purpose changes 70 of 400), and a vector or float variable as an object with one member (0 new, 4 nearer, 9 further).

**82.6 Tree or leaf** (`rc/rcalt.leaf.cs`, option `leaf`, `RC_LEAF`; read). OptLeftWeightTree 100abf60 and FactCanonSort 100ac2c0 sort the operands of a vector operation by falling weight when its word in the table of intrinsics has bit 0x800000. Each of the 174 operations with two operands of one type
was probed with an expression against a load in both orders: 32 are sorted (add, mul, and, or, xor, cmpeq, cmpneq, the saturated and high/low products of integers), 142 keep the order of the source (sub, div, min, max, shuffle, unpack ..). An expression worked out for this place only always weighs more than a variable
or a place in memory. So `movaps a,[load]; mulps a,t` with t read nowhere else says that t was no expression when the operands were sorted. Probes (18 ways to write one value): a plain variable, a member of a struct or union, a reference argument, a copy are all moved into their reader (GoptSingleUseCopyProp 1010c770) and
become the expression; an array, a variable whose address is taken, a value read twice and a value with an effect behind it (`__assume(1)`) stay what they are. The text gets an array of one. For floats the two forms give the same code; for integers the load beside a leaf stays an instruction of its own (seen in the probe,
the routine was not looked for).

**82.7 Loads, stored values and places of vector statements** (`rc/rcalt.vec.cs`, search kinds `vload`, `vback`, `place`; choice). Functions over 16-byte objects handed around by reference read their arguments from memory at every use and read a stored result back; GoptOptimizeInstr 1005a7a0 shares the values again, but the
candidates of the allocator (NColPrioritizeCandidates 10184d70) are others than with one variable per load. The order of independent statements is lost: Schedule 100bf7e0 mixes them. Recorded for 235 known vector functions (`rc unsched`, 720 stretches of eight and more instructions): 28 keep their order, 13.3 % of the pairs
that could stand either way are turned round, and the best order made from the bytes alone (depth first along the register dependences, a copy that is destroyed directly in front of its operation) still has 11.2 % wrong. So the order is a choice for the search.

**82.8 How much the operand sort costs** (measured, no rule). OptLeftWeightTree 100abf60 hands its comparison (OptCmpHashVal 100aabb0) to a stable merge sort. With a comparison that always answers "equal" (`RC_CLPATCH=100ac13f=74710410`, a question to the compiler, never for a result) the operands stay as written.
On the first texts of 297 known vector functions 62 come nearer and 75 move away, the median stays at 74 lines. So the order of the operands, and the numbers of the variables behind it, is not what keeps vector functions apart.

## 83. Loops rolled out, objects of floats, block operations (29 December, afternoon)

"Read" = the routine was read in the decompiled compiler; "choice" = the bytes do not decide it, the search tries it; "not verified" = the effect was seen on probes or functions, the routine that decides it was not found.

**83.1 Complete unrolling undone** (`rc/rcroll.cs`; read). LurDetermineDoUnrollAmount 10086ac0 asks LurCompletelyUnroll 101a0370 first: a loop with a known count of at most 10, at most 44 operations and 4 blocks is written out. Runs of statements that are alike but
for one step in addresses and numbers are written as a loop again, the longest run first, inner lists first. A fill or copy of single elements below 8 bytes is left alone (such a loop becomes a block operation). Whether the source had the loop or the list is a choice.

**83.2 Three or four floats as one object** (`rc/rctriple*.cs`, option `ops` and search kind `vec`; choice). Members that are set in place give the same code as loose floats (0 of 800 texts change), so the object itself decides nothing for scalar floats. What it changes:
the order of the calculations (arguments of a constructor are evaluated from the last to the first), copies made as a whole, the place in the frame, and values the optimizer cannot put into their reader because the next member is set first (GoptSingleUseCopyProp
1010c770, read). The operators of one small class are written in the usual ways (constructor, copy, member by member, dot product by value); which one it was leaves no other trace.

**83.3 Loops given to one block operation** (`rc/rcloop.fill.cs`, option `block`; read). LoptBlockMoveInit 10158ea0, LoptCalcBlockLength 10157cc0, LoptGenerateBlockMoveInit 10157e20: `if (a < n) fill(p + a*S, x, (n - a)*S)` was a loop over the elements. Several with one
count came from one loop, in turned order. LoptCheckBlockMoveInitInterf 10158520: two different objects give `memcpy`; `memmove` needs two parts of one object.

**83.4 A fill cut into single stores** (`rc/rclow.fill.cs`, options `fill`, `fillz`; read). CgiMemset 10153e30, CgiGcpuMemsetUnrollWorthIt 101ae970 (at most 128 bytes and fewer than ten elements with /O2, fewer than four with /O1), CgiSetupXVal 1014d300, CgiUnrollBlockIntrin 10151a10.
Sign that it was one fill: the byte stands in the whole register though it is stored in parts, a variable byte was spread, or a whole piece is set again before anything read it (GoptDeadStores 1009cb80 would have removed a store of its own).

**83.5 Sums with a constant** (`rc/rclow.sums.cs`, options `step2`, `inl1`; read). BuildAddr 10062950 makes `sub` when the result goes into the same variable or the operand has a link to its definition, else `lea`, printed as `add r,-C` (LoFinalLower 100b00b0).

**83.6 Order of operands from the numbers of the variables** (`rc/rclow.numbers.cs`, options `numb`, `ntst`; read, section 8). FactCanonSort 100ac2c0 and OptLeftWeightTree 100abf60 sort by falling keys; `(void)v;` in front of the body gives a variable its number and makes no code.

**83.7 What a call leaves alone** (`rc/rclow.quiet.cs`, options `quiet`, `cins`; read). A member of an object whose address went out, loaded three times or more into one register that lives over a call: the call cannot write it. ItfBuildCallInterf 100d0d40 and
ItfBuildNoAliasCallInterf 101a06d0 allow that for a `noalias` callee without a pointer to the object. `cins`: a constant inside the calculation of the next statement stands behind it (SchSelectInstrs 100e5600, ties SchAddToReadyList 100e5ea0).

**83.8 Iterator objects** (`rc/rcalt.byref.cs`, option `itr`; read). A place in the frame that is only stored while the value stays in its register, with a locked instruction later: an object of one member whose address was taken. ComputeAddressTaken 1010be60,
ComputeReachesAndAliases 101ca080: the volatile access may read every variable whose address was taken, so the last stores stay (GdfRemoveDeadStores 1009ea20, RewriteAsGlobregs 100e1f70).

**83.9 Container pointers** (`rc/rclow.g.cs`, options `own1`, `own2`). `own2` (read): Schedule 100bf7e0 would have taken a load in front of a store through the same variable, so the load had a pointer of its own. `own1` (one pointer per container instead of one for all
repeated places): a rule of thumb, no routine decides it.

**83.10 Values handed to an expanded function** (`rc/rcargs.cs`, option and search step `args`; choice). Reads of a group of members that all stand in front of the first store were arguments, evaluated from the last to the first (LoProcessArgs 10147180 for real calls; the
expanded call keeps that order).

**83.11 Float neighbours** (`rc/rclow.kin.cs`, option `fkin`; read). A zero stored between two floats, or a float copied from memory to memory, is an integer instruction: LoTurnFloatIntoInt 1014dfb0 through a pointer, GrgAvoidFpConstantLoads 1016ad10 for objects of the frame.
The neighbours say the type. `fbits` (`rclow.b.cs`) does the same for stored constants.

**83.12 A truth value whose compare reads memory** (`rc/rclow.flagged.cs`, option `flg1`; read). LoFinalLower 100b00b0 makes compare and `setcc` of one statement; Schedule may put a store between them.

**83.13 Constants as one 16-byte value** (search steps `join`, `apart`; read, 68.5). RdrConstantVectorInitToIntrin 1004f200 joins neighbouring signed constants that fill 16 bytes of an object of 64 bytes or more; unsigned ones stay apart. Both ways are tried.

**83.14 One place in the frame, several widths** (`rc/rclow.lives.cs` `apart`, option `livw`). StackPack::colorElemental 10052ec0 (read) gives one place to variables whose lives never meet; the lives come from ComputeLocalLiveness 100d4540 and ComputeReachesAndAliases 101ca080 (read).
So an 8-byte place that is stored and read with 4 bytes in one life and with 8 in another held two variables: a life without its address taken is printed as a plain variable (the allocator had spilled it), one whose address goes out as an object in a scope of its own.
Lives of one width stay one variable, the bytes do not tell them apart. Also in the home places of parameters that do not exist. On 400 functions of 900 to 2,000 bytes: 0 exact more, 8 nearer (one from 70 rows to 6), 3 further; on smaller functions one exact first text was lost (temporaries that were
one object), the search tries both (`apart`).

**83.15 Members handed to an expanded constructor** (`rc/rcargs.cs`, option `args`, off for the first text). As values in the order of the arguments (LoProcessArgs 10147180, ActualsToFormals 10060930). Plain assignments give the same stores in another order of loads, and the bytes do not show which one it was: as a default it repaired
some functions and broke others, so it is a step of the search.

## 84. The allocator and the scheduler asked backwards inside the reader (29 December, evening)

**84.1 The allocator** (`model/ColorWhy.cs`, `rc/rcobjs.cs`, tools `objwhy`, `colorder`). Given: our text, its machine code and the machine code wanted, matched as far as they match. The compiler's own list for our text goes through the proven allocator model. NColPrioritizeCandidates
10184d70 (read): every value whose type class is outside 1 to 4 (floats, vectors, and also structs, unions and arrays of 1, 2, 4 or 8 bytes that are used as a whole) goes into a list of its own that is served in front of all whole numbers. So a variable that has to
be served earlier was an object with one member. (The question puts new objects in front of all others; the routine sorts them among themselves by the rules for whole numbers. That only changes which one is suggested first.) The question tries that for every variable and keeps what brings more registers right; the names of the values come from the compiler's own record (`cname`), lives of several joined variables have none.
Two variables that have to share a register were one (`joins`). On first texts of 900 to 2,000 bytes: 171 nearer, 3 further.

**84.2 The scheduler** (`model/ScheduleWhy.cs`, `rc/rcback.cs`, tool `backask`). New answers: `later` (the instruction that was taken first stands behind the other one: a second variable, set there) and `shared` (two accesses of one pointer that need no order). On 382 first texts
3 more exact, 36 to 39 nearer; 64 answers cannot be written as C++ yet.

**84.3 A reload that is jumped over.** Enterloads 100cd7a0 and GrgAirlockEnterloads 100cdf60 (read) put the load of a register candidate that also lives in memory on the one edge where its value is not in the register. A local variable gives that only when its address is taken; a
parameter of a class type stays in memory without that. Of 35 such places in 400 big functions 16 are plain spills of the allocator, 19 have the address taken: no gap of its own.

**84.4 The clock of the search** (`rcread.search`, `RC_STRETCH`, 10). A text that gets better gives the search its time again: a large function needs many steps one after the other. The number of restarts is not limited, the total is: ten times the limit for each starting text
(120 s at 12 s), and the time of the questions to the passes comes on top. So results with "12 s per start" from before 29 December are not comparable with newer ones. A start whose machine code and steps are those of an earlier start is dropped.

**84.5 Which pass made it** (`rc births`). For the instructions our text has too much: the first of the compiler's lists that holds each of them (front end, optimizer, lowering, late optimizer, registers and later).

**84.6 The inliner and the copies asked backwards** (`model/InlineWhy.cs`, `rc/rcinl2.cs`; `model/CopyWhy.cs`, `rc/rccopy2.cs`). ActualsToFormals 10060930 (read) makes variables without a name for the arguments of an expanded function, and the passes that ask for the name treat them differently (81).
The first question makes chosen variables of our text nameless in a copy of the compiler's memory in front of GlobalOptimize 1009c270 and asks the proven chain for the bytes; what brings the wanted bytes nearer is written as `inner(..)` in the text. The second does the same with copies and expressions
(one variable instead of two, an expression worked out again instead of kept, a value kept instead of worked out again: GoptCopyPropagation 1005aca0, GoptCanCopyValue 1010f280, GoptSingleUseCopyProp 1010c770). Both are steps of the search; in first texts they are off (`RC_INLW`, `RC_COPYW`).

**84.7 A value handed to an expanded function** (`rc/rcalt.handed.cs`; read). `v = inner(..)` expanded and `v = call(v)` later gives other registers than one variable for both: NColBuildInfo and NColAddRegPrefRange 101850c0 give the wish for the argument register to the piece between the two only, and NColPrioritizeCandidates 10184d70 counts that wish only in the 15 instructions next to the copy. Step `value handed to vN`.

**84.8 Neighbours in the frame as one object** (`rc/rcalt.group.cs`; read). Everything that is decided by symbol is decided for a whole object: its place (StackPack::colorElemental 10052ec0), what a known address keeps alive (ComputeReachesAndAliases 101ca080, ComputeLocalLiveness 100d4540), and which stores of constants
are joined (PpSsaAreMemsCompatible 1007db50: two places with the same base symbol; PpSsaBlockSIMD 1007e0e0). The bytes show places only. Steps `one object ..` (up to eight neighbours), `two objects .. at N`, `every member .. on its own`, `plain vN`.

**84.9 Small objects copied as a whole** (`rc/rcalt.small.cs`; read). LoTrulySmallMB and LoMBAssign 10045f80 turn a block copy of 1, 2, 4 or 8 bytes into a plain `mov`, but only when the function is lowered: until then the optimizer sees a block, not a value. Step `small`. Its own gain was not measured.

## 85. The sweep: the search for big functions (29 December, night)

**85.1 What was measured.** 80 open functions of 900 to 2,000 bytes, every step of the search tried alone (637 texts each): all 80 have steps that help, 59 each on average, and the best single one takes 23 % of the differing rows. The search in rounds (`rcread.search`) takes a few of them and then its clock runs out.

**85.2 How it works** (`rc/rcread.sweep.cs`). Every step is compiled once alone (about 1,300 texts), all that help are written into one text one after the other, each kept when it still helps there, the others are tried again on the new text; then all of it again. In later rounds the steps that changed no row before
(6 of 10) come last. When no step lowers the rows any more, the steps that lower the number of wrong operations (`rcread.skeleton`: registers, frame places and order left out) are taken although the rows go up, three times at most and never twice from the same text; before that the steps of the way are left out one by one, and what the text does not need goes. An answer of the allocator, the scheduler or the inliner is a whole text; it is turned into a change of lines (`rc/rcread.patch.cs`) so that it can be written together with other steps. The nearest text of all stays the result. From 700 bytes on the full reader sweeps first
and then searches in rounds, in turn as long as one of them finds something, four turns at most (`rcread.steep`; a text that does not compile goes to the search in rounds only; `RC_BIG`, `RC_SWEEP_S`). In first texts it is off (`RC_SWEEP=SECONDS`).

**85.3 Several wrong decisions at once** (measured on exact texts of known functions into which all the decisions the reader takes the other way were written, 2 to 23 of them; `levels see`, `levels offer`, `levels mend`). A single wrong decision is undone nearly always (137 of 183, the rest are errors of the test).
With all of them wrong, 9 of 38 texts became exact again. Of the 119 steps that matter 94 still lower the rows or the wrong operations while everything else is wrong, so the count shows the way; what was missing was the step itself: it depended on what the lines around it look like (87.1). With the general form of
that step 22 of 38. When stuck by rows, the sweep goes on by operations until these are stuck too and then by rows again (`OPSFIRST`, `RC_SWEEP_OPS=0` off), and then takes steps against the count (`kick`, `RC_SWEEP_KICKS`, `RC_SWEEP_KICKBY`): a step that makes the text worse, with every other step that touches one of
its variables, judged as pairs; the result stays only when it ends nearer. What the instructions work out, followed back without registers, order, copies and spills (`rc/rcread.value.cs`, `values`), is nearly always right already: 1 % of the right steps change it. It is a condition a step must keep, not a guide.

## 86. Five further search forms: frame tails, aggregate sizes, delta loops, masked qwords, global bases (`rc/rcalt.forms.cs`, 30 December)

All five live behind `rcalt.forms(Src s)`, wired into `rcread.alternatives`, and can be turned off with `RC_forms=0`. Every step matches target declarations or statements by content, never by line number. Measured strictly on `big9` (900 to 2,000 bytes, `runs/low/claude/txt_big9_c312.json` and swept texts in `runs/low/sweep/`).

**86.1 Monolithic frame tail split and unbuilding local copies** (`mid-search`; read). `StackPack::colorElemental` `10052ec0`, `StackPack::StkAllocateAutomatic` `1005f9d0`, `MdmInitParamShadowUsage` `1008f910`, `LoMBAssign` `10045f80`. What is lost: `rcread.joined` can fuse negative-offset locals with positive-offset parameter shadow slots (`MdmInitParamShadowUsage` allocates unused home slots via `MdmAddDummyParams`) into one monolithic `struct { ... char xK[N]; tail... } vF;`, turning the saved-register gap into `char xK[N]` and inflating the stack frame by `N` bytes; similarly `rcagg.built` (`LoMBAssign`) can wrap direct member stores into stack-staged `U_v*` copies. What the bytes show: `sub rsp` too large by the padding gap (e.g. `+0x50` or `+0xb0`) and/or qword stack-copy sequences where the game emits direct `movss` member stores. Probe: 0/400 on raw `big9` first texts (mid-search form, fires after `joined`/`built`); on swept `big9` texts `0x14025fa40` 24→9 (-15), `0x140b1f0d0` 55→41 (-14), `0x141611860` 51→28 (-23, joint `frame_tail` + `unbuild 2`).

**86.2 Shrinking oversized unions and padded scalar structs** (read). `StackPack::StkAllocateAutomatic` `1005f9d0`, `StackPack::colorElemental` `10052ec0`, `MdmCalculateFrameInfo` `1006c4c0`. What is lost: the lifter sizes `union U_v*` (`char all[N]`) and trailing `struct U_v*` padding (`char pK[M]`) from the gap to the next frame offset even when that gap was alignment or a dead spill; `StkAllocateAutomatic` calls `allotemp` with the declared size, inflating the frame. What the bytes show: `sub rsp` larger than the game by 8–16 bytes with shifted frame offsets while no access reaches past `maxFieldEnd`. Probe: 214/400 `big9` first texts have `union U_v*` with `char all[N]` and 121/400 have trailing `char pK[M]`; on swept `big9` texts `0x1403df920` 28→9 (-19, `shrink union U_v3 24->16`), `0x140c48ed0` 82→80 (-2, `unwrap padded scalar v29`).

**86.3 Strength-reduced pointer-delta loops undone** (read). `LoptStrengthReduce` `1015e900`, `LurUnroll` `100866b0`, `LurUnrollLoop` `1015b780`, `LurDetermineDoUnrollAmount` `10086ac0`. What is lost: `LoptStrengthReduce` turns two lockstep array pointers (`dst[i]`, `src[i]`) into one pointer `p += S` plus a base delta `d = other - base` (`*(T*)(p + d + k)`). When that already-reduced loop is fed back into `cl`, `LurUnrollLoop` / `LurDetermineDoUnrollAmount` declines to unroll or picks different induction variables. What the bytes show: a 4x unrolled copy loop (`cmp r10, 4; jl`) or lockstep strength-reduced copies where our text keeps the delta form un-unrolled. Probe: handles both `while (i < n)` and `do { ... } while` delta loops; on `big9` `0x141edfad0` 152→28 (-124 rows, skeleton 148→0) and `0x1419aa010` first text 196→183 (-13 rows, skeleton 68→62).

**86.4 64-bit low-mask stores kept as `and` instead of narrowed** (`rare`; read). `LoLowerTuple` `10146070` (`case 0x531`, `OPBAND`), `CmdIdentifyImmedCandidates` `10067bc0`, `GrgRewriteImmedAsReg` `10188c00`. What is lost: in `LoLowerTuple` `case 0x531`, an `OPBAND` on a register/local with constant `0xff`, `0xffff`, or `0xffffffff` (`lo32 == -1, hi32 == 0`) is lowered to `MOVZX` (`0x160`/`0x162`/`0x161`), and a plain `*(s8*)p = *(s8*)p & 0xffffffffi64` narrows to a 32-bit zero store to `[p+4]`. Rewriting to `*(volatile u8*)p &= MASK` (or combining with an adjacent `| X`) keeps the memory `AND` (`MapOpcode(10)`), allowing `CmdIdentifyImmedCandidates` + `GrgRewriteImmedAsReg` to hoist `0xffffffff` into a register reused for `-1` increments. What the bytes show: `mov r32, 0xffffffff; and qword [p], r64` (often paired with `add ..., r32` instead of `dec`) against our `mov dword [p+4], 0`. Probe: rare (2/400 `big9` first texts); on `0x1407ae940` 40→38 (-2 rows).

**86.5 Clustered `DAT_HEX[]` globals sharing one base** (read). `AddrModes` `10062620`, `BuildAddr` `10062950`, `GoptOptimizeInstr` `1005a7a0`, `GoptCommonSubExpression` `101565b0`. What is lost: fields or parallel arrays of one static object in `.data`/`.bss` are lifted as separate `extern "C" char DAT_HEX[];` symbols; `cl` cannot relate distinct external symbols, so `GoptCommonSubExpression` + `AddrModes`/`BuildAddr` cannot share one `lea r, [rip + base]` across them. What the bytes show: one `lea r, [rip + base]` feeding multiple `[r + idx*S + disp]` operands to addresses within `0x1000` bytes. Probe: 189/400 `big9` first texts declare 2+ `char DAT_HEX[]` globals; on `0x140f59490` 151→142 (-9 rows).

## 87. Objects, repeated loads and loop steps in vector code; flow and addresses asked backwards (30 December, night)

How the forms were found: the exact text of a known function is changed one property at a time into what the reader writes, and the wrong lines are counted. In a loop of matrix products (about twelve functions of one kind) only four properties matter: an object of three vectors
written as loose variables (80 lines), two running pointers that are objects of their own (16), zeros copied from one variable instead of set one by one (8), the rows of the matrix named instead of read at every use (8). Types of the counters, unions, the order of the operands of a sum and
the type of the result change nothing. The rules below are choices: the bytes allow both forms.

**87.1 Several vectors in one object** (`rc/rcalt.rows.cs`, option `rows`, `RC_ROWS`, default `a`; search kind `rows`; read). GoptSingleUseCopyProp 1010c770 puts a value that is read once into its reader, but never a definition that sets its variable only in part. The summands of several sums
(`x = add(E, x); y = add(F, y);`) that come from one expanded function are members of one object: all of them are worked out first, the sums follow. `b` (vectors calculated alike) is a search step only.
The order in which the members are worked out is a decision of its own: a loose value is folded back into its reader and loses its place among the others, a member keeps it. In a loop of matrix products the order 1 2 3 gives the same 94 wrong lines as no object at all, the order 2 3 1 gives 24.
So the search step takes two to four statements of one shape in one straight piece, makes the same part of each a member of one object, and offers the orders (`parts`, `asparts`; two members: both, three: all six, four: four of them). Two to four neighbouring vectors that are set once can become one object too (`near`).

**87.2 A load written out at every use** (`rc/rcalt.reread.cs`, option `again`, `RC_AGAIN`, default `v` = vectors; search kind `again`). An expanded function that takes its argument by reference reads it again at every use; GlobalOptimize 1009c270 puts equal loads together as long as nothing is
stored in between. A variable has the life the source gave it, a common expression gets a temporary of its own. As a default for floats and whole numbers it brings nothing (400 functions of 900 to 2,000 bytes: 32 nearer, 32 further).

Measured together on 297 known vector functions, first texts: wrong lines 21,005 to 19,386, middle case 73 to 68, 82 nearer, 37 further; each alone 20,842 and 20,693. On 400 random functions of 900 to 2,000 bytes: 51,827 to 51,581, 27 nearer, 21 further, none newly exact.

**87.3 The lowest lane straight to and from memory** (`rc/rcalt.lane.cs`, option `lane`, `RC_LANE`, default `sdl`; choice). `*p = _mm_cvtss_f32(v)` as `_mm_store_ss(p, v)`, the same for doubles, `_mm_set_sd(*p)` as `_mm_load_sd(p)`. The intrinsics are operations of their own in the
compiler's list (a load of 16 bytes' type against a load of a double that is widened). 48 of 297 vector functions nearer, 12 further.

**87.4 A loop's own steps at the end of its body** (`rc/rcalt.step.cs`, option `step`, `RC_STEP`; read). `for (..; ..; p += 16)`: Schedule 100bf7e0 moves the addition up to any place where it is ready, and the lifter writes it where the bytes have it. A step whose variable is not read
again before the end of the body goes back there.

**87.5 Globals near each other as members of one object** (`rc/rcalt.globj.cs`, option `globj`, `RC_GLOBJ`, off; search kind `globj`; read). PpSsaAreMemsCompatible 1007db50 and PpSsaBlockSIMD 1007e0e0 join stores only when both have the same symbol. As a default no gain at any distance
(up to 0 bytes apart 6 nearer, 10 further; 4: 11 and 13; 16: 9 and 24).

**87.6 Flow and addresses asked backwards** (`model/FlowWhy.cs`, `model/AddrWhy.cs`, `rc/rcflow2.cs`, switches `RC_FLOWW`, `RC_ADDRW`). Block order, shared ends, `?:` against a branch (FgDFOReorderLoopRecogEx 10107f20, FgTryTailMerge 100b6d60, FgDoCommonTailMerge 100b4e10, MscBuildQuestion 1004e330),
and the address of a member kept in a variable or written out (BuildAddr 10062950, GoptOptimizeInstr 1005a7a0, GoptCanCopyValue 1010f280). Asked at the first text of every round of the search. In the sweep they are off (`RC_SWEEP_FLOW=1`, `RC_SWEEP_ADDR=1`, `RC_SWEEP_COPY=1`): 40 open functions, 3 nearer, 12 further, none newly exact; the sweep has those steps already and the questions take its time.

## 88. Statements over whole 3D points, and what the search starts from (30 December, morning)

**88.1 What is lost.** The source calculates with objects of three floats: copy, scale in place, add in place, dot product. GlobalOptimize 1009c270 works on the single floats: common subexpressions and kept values (GoptOptimizeBlock 1005a0d0, GoptOptimizeInstr 1005a7a0) join x, y and z of
different statements, GoptSingleUseCopyProp 1010c770 folds values that are read once into their readers, and copies of floats that are only moved are made with whole numbers (LoTurnFloatIntoInt 1014dfb0). What is left in the bytes is a mix of sums; which floats belong together is still visible
(three neighbouring places, three calculations of one shape).

**88.2 The way back** (`rc/rctriple.flat.cs`, `rctriple.ops.cs`, `rctriple.own.cs`; search kind `points`, `RC_OPS=STYLE` for the first text). In front of the search for groups of three: copies made with whole numbers become float copies again where three neighbours are copied (`ints`), the calculation of a stored
value goes back into its store and later readers read the place (`sink`), an object that is only a copy of a place is the place (`copied`), an object smaller than a point is taken apart (`loosen`), a shared float load is read again at every use (`again`). Then statements of one shape in x, y and z become one
statement of the class `V3`, a member that is set once more by itself keeps that statement.
Read: a load never passes a store that may write the same place (DagBuildGraph 100e29e0). So a statement that uses a shared load behind such a store stood in front of it in the source, and is put there. Two places are known to be different when they have the same base and other offsets, or are two globals or two
objects of the frame; two pointers are not.
Choice (steps of the search): operators that work on a copy or in place (`class STYLE`, `inplace`), dot products by members or by the operator, a point read once into an object or read at its place at every use (`hold`), two objects as one (`one object`), arguments by value or by reference.

**88.3 Measured from the bytes** (61 functions of 900 to 2,000 bytes nobody looked at, 10 or more float operations, no packed vectors; search with 3,000 texts each): exact 0 before, 3 now; median 56 to 45 wrong lines, 5,225 to 4,735 in all.

**88.4 Two texts to start from** (`rcread.sweep`, `RC_SWEEP_POINTS`). No step by step way leads from loose floats to points: half of the way is worse than either end. A trial of both costs more than it brings (60 functions: 4,820 wrong lines against 4,310 with one start). The start is chosen by the first texts: points when they have
less than nine tenths of the wrong operations (43 functions with points: 2,709 lines; always loose 2,894; the best choice for each 2,590). The tenth is a choice and was taken from these 43 functions; on the 61 others it brings 4,789 to 4,735.

**88.5 The budget of the search in texts** (`RC_SWEEP_RATE`, texts a second; 0 = the clock). With the clock a result depends on what else the machine does; for a comparison of two versions the budget is counted in texts.

**88.6 A float constant that is a variable of the source** (`rc/rcalt.lit.cs`, `RC_SWEEP_LITS`, search kind `lit`; choice). The linker puts equal read-only data at one address, so the bytes do not tell a literal from a constant variable; only the code around it does. Eight of eight functions with FLT_MAX come nearer (28 to 17, 25 to 9,
51 to 35 lines), other values hardly matter.

**88.7 Not decidable from the bytes: how many symbols came before.** The operands of a sum are sorted by a hash that contains the number of the symbol (OptHashNode 100ac8c0), numbers are given in blocks of 32 (SymAlloc 100a8c60, SymAllocPool 10093a80). `levels pads` puts unused variables in front (`rc/rcalt.pad.cs`, a test only): 90 open
texts, 14 nearer, 7,070 to 7,028 lines, none exact. No rule made of it.

## 89. Does the text do what the program does? (30 December)

**89.1 The question** (`rc/rcrun.cs`; `rc rcrun ADDR FILE.cpp`). A count of differing lines does not say whether a text is a wrong reading or the same calculation written another way. Both machine codes are run by a small interpreter in the same made-up memory: a place nobody wrote holds a value that
depends only on its address and a seed, a call gives back a made-up value and may write one byte into an object of the frame whose address it gets. Compared are the calls and their arguments, what stands in memory outside the frame at every call, and the result; places of the frame are equal wherever
they lie, floats up to rounding. No answer for instructions the interpreter does not know, and none where a made-up index leaves the frame. A difference can also mean that two made-up addresses are the same: then the text keeps a value the program reads again behind a store, or the other way round.
24 seeds take 5 to 42 ms.

**89.2 Wrong readings, corrected** (400 functions of 900 to 2,000 bytes: 30 first texts did something else).
- `int3` that does not stand behind a call is `__debugbreak()`; control goes on behind it. (Not verified in the code; before it was read as "the call in front never comes back".)
- A loop limit that LurHoistConverts 10049d40 widened and that is read elsewhere too keeps its own variable next to the 4-byte one of the loop.
- An indexed access to the frame whose index was stepped between the address and the access (SchmdBreakDep 100e5fa0) belongs to the object of the address before the step (`RC_IXB`).
- An unsigned 32-bit value made from a float and widened to 64 bits keeps the 32-bit step in between (`RC_UZF`).
- A loop whose pointer starts at a place of the frame, with a constant step and a constant number of rounds, runs over one array: StackPack::colorElemental 10052ec0 gives a symbol one place, and a pointer of the source stays inside its object (`rc/rclow.walks.cs`, `RC_WALKS`, `WALK_SAY=1`).
- `movss` and `movsd` between registers keep the upper elements of the target. A plain copy of a float is `movaps` (no copy for MscIsTupCopy 10067fe0), so this is `_mm_move_ss` / `_mm_move_sd` when the target held a vector and the whole register is read afterwards; behind `xorps a,a` it is `_mm_set_ss`, in front
  of `shufps a,a,0` `_mm_set1_ps` (`RC_MERGE`).

**89.3 The search must not leave the meaning** (`rcread.sweep`, `RC_SWEEP_KEEP`). Of 60 texts after a search of 240 s each 17 did something else than the program, of their first texts 1: a wrong step can lower the count of lines, and no step that keeps the meaning leads back. 171 of 2,248 steps that lowered
the count in the first rounds changed the meaning, of all kinds. Now such a step is only taken when the text still does the same for every seed for which the first text did.

## 90. Tests, jumps and conditional moves that are still there for a reason (30 December, `rc/rclow.surv.cs`)

Every rule here starts from an instruction the optimizer would have removed if the source had the plain form. `RC_OFF=name,name` or the option `name=0` switches one off. The probes are in the private results folder.

- **A test that stays although one way into it has a known outcome** (`surv`). GoptConstantFoldCompareBlk 101119f0 leads a way on which the tested variable is a constant past the test; from the start of the block it passes only over labels, jumps, marks, artificial statements and one load. The test is there, so a statement
  stood in front of it until the optimizer was done, and it left no instruction: the address of a member behind the tested pointer, which AddrModes 10062620 later writes into the accesses. GoptSingleUseCopyProp 1010c770 puts an address with one reader back, unless an assertion stands behind it.
- **Two order tests of one value against one constant** (`limf`). GdfInsertAssertion 100bf0f0 enters what the first test proves with the operands it has at that moment, and a later test is found by its operands. The second test is there: the first one had its constant in a variable, on the left. Which routine removes the implied test
  otherwise is not verified in the code (by probe).
- **A test for 0 behind an access through the same pointer** (`thru`). GdfInsertAssertions 100c0280 knows behind an access that the pointer is not 0. The test is there: the access went through another variable, the address of the member.
- **A conditional move and a jump on one question** (`csame`). Around an assignment an `if` would have been led past the second test (101119f0); a `?:` is one statement and stays.
- **A jump round one plain copy** (`arms`, `slot`). SsaSearchCmovs 1009bd50 and SsaValidateCmovBlock 1009bef0 make a conditional move of an arm that is one plain assignment. A jump says that the arm held more: the calculation behind the join stood in both arms (FgTryTailMerge 100b6d60 joins the ends; by probe), or the arm
  wrote a place of the frame that is written again before anything reads it (GdfRemoveDeadStores 1009ea20; by probe).
- **Merging two variables** (`rcalt.lives`, `RC_OFF=lives`). The steps `one` and `join` of the search no longer merge variables that hold different values at the same time.
- `vtwo` (one place in memory tested twice with nothing in between is volatile) was met in one function only and is off (`vtwo=1`).

## 91. Zeros and start values (30 December)

CmdIdentifyImmedCandidates 10067bc0 and GrgRewriteImmedAsReg 10188c00 put a whole-number constant that is used several times into one register for the whole function. What the bytes show instead says what the source had.

- **A counter that starts out of such a register** (`rc/rclow.start.cs`, `RC_STRT`). NColCombineLifetimes 101475b0 joins the copy `i = 0` with the register of the constant, so nothing stands in front of the inner loop; the register is set at the start of the function and behind the loop. The counter is set in front of its loop again.
- **Zeros written as constants into objects of the frame** (`rc/rclow.zpair.cs`, `RC_ZPRS`). Two or more in one block without a call in between are floats: a float 0 becomes a whole number only behind that step (GrgAvoidFpConstantLoads 1016ad10), and PpSsaCombineStores 1007de40 joins two neighbours to 8 bytes. Not for a place that
  is read or set as one whole number of 8 bytes elsewhere.
- **A run of zero stores with a zero register of its own** beside another zero store on the same way (`fillo` in `rc/rclow.zrun.cs`, `RC_FILLO`) is a block operation (CgiSetupXVal 1014d300, CgiMemset 10153e30): as plain stores they would all share one register. Nothing is said when every saved register is in use. That
  `lea q,[r+C]` out of the zero register is no reader of the source is not verified in the code.
- **Zero stores that are set again and still stand there** (`fillr`, `RC_FILLR`). GdfRemoveDeadStores 1009ea20 keeps a store to an object whose address is taken when a load through a loaded pointer stands in between (GdfUpdateDeadKillForAliasedSyms 1014c640): plain stores of a constructor, no `memset`.
- **A counter read behind its loop** (`rc/rclow.spent.cs`, `RC_SPNT`). Behind `dec r; jne` the register is known to hold 0, and CleanSsaMdSubstConst 1013f7e0 (CleanSsaProveDef1EqLeaf 1013f8b0) reads constants of the source out of it. The readers get the constant 0 again.
- `RC_SHLO` (`rc/rclow.shl.cs`: products by a power of two under `|` and `^` written as shifts; OptTdCanonTree 1004c1f0, Factoring 100ae870) brought nothing on the big functions and is off.

## 92. Which decisions in front of the allocator are wrong: told from calculated values (30 December, `rc/rcrun.values.cs`)

One wrong decision of the optimizer moves registers, copies and frame places all over a big function, so neither the differing lines nor the differing operations say how many decisions are wrong. Here both machine codes are run with the same made-up inputs (24 starts), and every instruction gets a signature: its kind and the
values it produced. Instructions of one kind with one signature belong together whatever register or place they use. What is left over on one side is counted.

- **Counted**: calculations with whole numbers, floats and vectors, conversions, compares, jumps, `set` and `cmov`, loads and stores outside the frame. A load counts the same alone or inside another instruction, `lea` like `add`.
- **Left out** (work of NColor 10066390, GrgIdentifyCandidates 100de7e0, StackPack::colorElemental 10052ec0 and Schedule 100bf7e0): copies between registers, loads and stores of the frame, constants, addresses of the frame. Addresses of constants are compared by what stands there.
- **Limits**: code no made-up input reaches is not seen, and two instructions that always give the same value count as one kind. An object of the source that lives in the frame is left out together with the spills.
- **The search** (`rcread.sweep`) can go by this count first and by the lines after it (`RC_SWEEP_EARLY=1`). Measured, that was worse, so it is off; the lines decide. The count is used by the search place by place instead (section 95).
- **A calculation that stands twice** although nothing it reads has changed: OptHashNode 100ac8c0 and GoptCommonSubExpression 101565b0 share equal expressions by the names of their operands, so the source had two names for one value there.

## 93. Library functions the compiler knows by name (30 December, `rc/rccallee.cs`)

- **Compiler**: CgiLowerIntrin 10151f20 has no instructions for most of the mathematical functions and hands them to CgiChangeToCall 10151710, which makes a call with the library's name out of the built-in operation. In front of that the optimizer saw no call: a built-in function changes no variable (WpaTupIsNoAliasIntrinsicCall 100cf840 for the memory and string functions; it says nothing about the mathematical ones, for them this is seen in lists, not verified in the code), and its arguments are put in where it is used.
- **Reader**: a call whose target is an import with such a name is written with the name and the library's types: `sin` to `log10`, `pow`, `fmod`, `atan2`, `sqrt`, `floor`, `ceil`, each for `float` and `double`; `memset`, `memcpy`, `memcmp`.
- **What a call says about the size** (CgiBestBlockIntrinExpansionMethod 101533f0, CgiMemcpy 10152e80, /O2): a `memset` of a constant size is expanded into up to 9 pieces, so a call with 40 to 79 bytes had a pointer to a type aligned to 4 (a pointer to `char` would give pieces of 8); a `memcpy` of an unknown size is a call; above 128 bytes `CgiMemcpy` takes other ways than single pieces (which one of them ends in a call was not probed here). A call of `strcmp`, `strlen`, or `memcmp` with a constant size was no built-in function there and stays anonymous.
- **Measured** (400 known random functions of 900 to 2,000 bytes, first texts): 29 texts change, 3,825 -> 3,876 different lines, so about even; one function of 1,310 bytes gets further away although its source does call `cosf` and `sinf`: another decision of the text was wrong and hidden by the anonymous call. Limits for /O1: not in the rule.

## 94. One object for each arm (30 December, `rc/rcalt.arms.cs`)

- **Source**: `const T& x = c ? T(..) : *q;` and every other `?:` of class type. The front end makes a temporary in each arm and goes on with the address of the one it made.
- **Compiler**: a pointer with one possible value is replaced by the object itself, a pointer to one of two objects is not (seen on six forms of one text: one object in both arms gives direct reads, two objects give reads through the pointer; the routine that decides it: not verified in the code). StackPack 10052ec0 gives both objects one place, FgTryTailMerge 100b6d60 joins the ends of the arms. The bytes then show one object whose address is taken for nothing: `lea r, [frame]`, then `mov .., [r]`.
- **Reader**: a step for every object that is filled in both arms of an `if`: an object of its own for each arm, with the fields used there, a pointer to it, the joined end written into both arms, the reads behind them through the pointer.
- **Where**: 6 of 60 functions of 900 to 2,000 bytes. Together with section 93 one of 963 bytes becomes exact by hand; as steps of the search: being measured.

## 95. Places: where two machine codes were decided differently in front of the allocator (30 December, `rc/rcrun.partners.cs`, `rcrun.webs.cs`, `rcrun.kinds.cs`, `rc/rcplace.cs`)

- **Pairs**: both machine codes run on the same made-up inputs, and again with single conditional jumps forced the other way. Instructions that saw the same values belong together, whatever registers they use. A call writes made-up values into the objects it is given; what is left unpaired is tried a second time with calls that overwrite the whole object, because an object in a place another one had before keeps old bytes (a matter of StackPack alone).
- **Places**: an instruction only one code has; a value of ours that is several values there, or the other way round. A place STARTS a difference when the other code has everything it reads; the others follow from one. What counts as a place is a choice of ours, made from which routine decides what (99.2) and checked on exact texts (all have none); it is not a rule of the compiler.
- **Not counted** (work of NColor 10066390 and of the frame): copies between registers, constants, the frame pointer, registers of the caller put away or brought back anywhere in the function (told by the value: it is still the one from the entry). Counted in the frame: a constant that is stored (constants are made again, never kept there), and what goes to or from an object whose address is taken (up to 128 bytes behind the address: a choice, the size does not stand in the bytes). Variables outside the function count since the evening of 30 December: a store always (with its address), a load when the place can be written; before, both were left out without being named here (`RC_RUNGLOBALS=0`: as before).
- **Jumps through a table** are followed one way after the other (`waysof`; `RC_RUNTABLES=0` off). Before, a run ended there, and nothing behind it was compared: in four look functions of 952 to 1,756 bytes only 29 to 76 instructions were paired, 228 to 397 now.
- **Search place by place** (`rcplace`, command `place`): level 1 takes only steps at a place, keeps the ones that remove places and make none, and writes them in together; level 2 takes only changes that make no new place and goes by the lines. Measured on 60 functions of 900 to 2,000 bytes before the corrections above: 5 exact against 6 with the old search, 5,310 different lines against 4,232. Not better yet.
- **Commands**: `placekinds OUT @LIST FOLDER` (the places by kind), `rcrun pairs ADDR FILE.cpp`, `hidden truth OUT @LIST FOLDER` (places beside a known source, for tests).
- **Added later on the same day**: a variable the allocator keeps in memory (read and written directly from its first byte, address never taken) is not counted, nor is the way through a jump table; a value that is cut differently follows when an instruction only one code has works on it. **Branches**: when no single step helps, the four nearest texts that lack a place stay open and get the steps at the places they made, up to three deep (`RC_PLACEDEEP`, `RC_PLACEDEPTH`, `RC_PLACEWIDTH`).

## 96. The index in place of a stepped pointer (30 December, `rc/rcalt.index.cs`)

- **Compiler**: LoptStrengthReduce 1015e900 and LoptCombineInductionVariables 1015f1c0 (sections 28, 40.6, 70). The first text undoes them where the bytes show it (`rcloop.natural`); where both forms are possible it keeps the pointer.
- **Reader**: for every loop with a counter and pointers that go with it, a step that writes base + counter * size + constant for each read, the base written out or kept in its variable; a second pointer with the same value plus a constant goes with it.
- **Reach**: 22 loops in 16 of 60 texts still had such pointers; offered in 30 of 400 first texts. One function of 1,090 bytes: 4 places -> 1 with this step alone.

## 97. One object that was several (30 December, `rc/rcalt.objects.cs`)

- **Compiler**: StackPack::ColorStackElements 100e1b40 puts an object into the place of another one when they never conflict (tested in `StackPack::colorElemental` 10052ec0) and the place is at least half as large; both start at its first byte.
- **Reader**: the object is another one inside a block, or from a statement on, where everything is filled before it is read and no write is left unread (GoptDeadStores 1009cb80 would have removed it); or it is cut at an address that is taken by itself.
- **Reach**: offered in 191 of 400 first texts (counted when it was written; no result file). Its gain alone was not measured.
- **The zero of a `memset`** (`rclow.fill.cs`, section on fills): another register holds 0 when every setting that reaches the place is `xor r,r`, also across loops. 17 of 400 first texts change, 1,215 -> 1,203 wrong decisions.

## 98. Level 2 judged by the register allocator (30 December, `rc/rcplace.regs.cs`, `model/ColorTaught.cs`, `model/ColorWhy.cs`)

**98.1 A value keeps its identity when the list changes** (`ColorWhy.same0`; read). NColInitializeSyms 1017a350 numbers the lifetimes by their first appearance in the list. The register wanted for a value was kept under that number, so after every moved or added instruction it belonged to another value. Now a value is led back to the one of the unchanged list by the instructions that write and read it.

**98.2 Silent steps** (`scripts/silent.cs`, test set). Nine functions with every calculation right, compared with their known sources in front of NColor 10066390: 601 single steps bring the list nearer to the source, 504 of them leave the finished code as it is. No kind of step is a safe default (each about as often right as wrong).

**98.3 The margin of a wrong decision** (`ColorWhy.Wrong.gap`; order of the values NColSortAndOrderLists 10185200 and NColColPriorityCompare 1018e350, free registers NColDeterminePhysregAvail 10069570). Every decision is judged with all earlier values in the machine code's registers. A wrong one says how far it is from turning over: the difference of the two priorities against their size when the rival is handled later in ours, the instructions two lives overlap when the register is taken, nothing gradual when one value of ours has several registers there. A step is taken when the sum falls, also a silent one. How the margin is weighed is ours, not the compiler's.

**98.4 Measured.** 9 texts: wrong decisions 48 -> 38; 30 texts of the older search: about 203 -> 166. No function became exact by it. Where a margin exists it leads to the right registers (one function of 972 bytes: 16 -> 2 differing lines, the rest is the frame); a third of the wrong decisions have none.

## 99. A pointer with two sources, and what counts as a wrong calculation (30 December)

**99.1 Reads through a register that holds a frame address** (`rc/rclow.merged.cs`, `rcalt.merged`, option `merged`, `RC_MERGED=0` off). `GoptCopyPropagation` 1005aca0, step 2, with `GoptFindCopyValue` 1005b2e0: while one copy `p = &x` is available on every way to an access
through p, the access becomes one of x itself. So machine code that takes the address of a frame place and reads through it, although the place could stand in the instruction, had a pointer with two sources: `c ? T(..) : T(..)` or a reference bound to one of two objects.
StackPack gives both objects one place, `FgTryTailMerge` 100b6d60 may join the two `lea`. The first text gets an object for each arm and a pointer; an object that lies inside a larger one of the text is cut out first. Not evidence: the frame pointer, r11 in the epilogue (`MdmGenEpilog` 100af9f0), an address with an index,
a pointer a loop steps.
Reach over 400 functions of 900 to 2,000 bytes: 15 have it from one place (13 straight, 3 behind a join), 12 texts change, no other text does. Causes in these 12 (99.2): fewer in 11. Rows alone mislead: 142 to 196 where the causes fell from 29 to 23. Another 38 functions have a pointer with two visible addresses; those the lifter already prints.

**99.2 Pairs of instructions** (`rc/rcrun.partners.cs`). Two instructions of the two codes are the same calculation when their inputs and their result have equal values in all runs. Four things made pairs fail although only the allocator or a late pass differed:
- the target of a load is also its base (`mov rcx, [rcx+8]` against `mov rcx, [rdx+8]`): two operands now, the written one stands under `>` + register (`rcrun.seat` for every user, also the teaching of the allocator);
- which of two operands is overwritten (`add a, b`, `add b, a`, `lea`): inputs and result are compared, not register by register (`NColSubsumption 1009ab40`, `PpSsaALUToLea` 10077c70); `RC_RUNSUMS=0` off;
- a constant in the instruction or in a register (`NColProcessCandidateRegion`, ch16.35), `cmp r, 0` and `test r, r`, `or r, -1` (`PpSsaMovMinusOne`) and `and x, 0`: one operand; `RC_RUNCONSTS=0` off;
- a call through a register: the call itself destroys the register, so its value behind the call says nothing.
Fifth, in the count of lives (`rcrun.webs.cs`): the overwritten operand of a two-operand instruction is no tie (NColSubsumption 1009ab40 and PpSsaALUToLea 10077c70 choose it), a copy into a register with one definition belongs to its source, a life of constants only is left out. Sixth: the epilogue's `lea r11,[rsp+N]`
(MdmGenEpilog 100af9f0), registers a call destroys, and the address of a global that the other code makes too (kept or made again is the allocator's choice, NColProcessCandidateRegion 10068680 step 6) do not count.
Seventh: the stack protection value (`xor r, rsp`; MdmGenProlog 10092c80, MdmGenEpilog 100af9f0) only says how large the frame is. Eighth: an operand an operation reads from memory is taken by its value like a register, and a load whose value the other code reads in exactly one operation is no
place: folding a value that is used once is the allocator's (`NColSourceOfLoadCanBeFolded` 100cad40, `NColDoLoadFold` 101b3e30, which look at all readers; that the reader is a single one is a condition of ours, not theirs); `RC_RUNFOLDS=0` off.
Over the 400 first texts: causes 7,421 -> 5,072, places 22,753 -> 17,374 (the eighth point alone: 5,394 -> 5,072; causes fewer in 106 functions, more in 28; places fewer in 146, more in 5). "One zero shared by several variables" (seen as a missing source form before) was mostly the third point.

**99.3 Loops: what the counter's width says** (read, not a rule yet). `LurHoistConverts` 10049d40 gives an `int` counter an 8-byte twin only for conversions that stand below the address of a copy or load; an element read inside an argument of a call or intrinsic keeps the 4-byte counter, and
`LurTryWidenComparison` 1004a170 then leaves the test at 4 bytes. `LurCompletelyUnroll` 101a0370 takes a loop away with a constant count up to 10, at most 4 blocks and 44 tuples: a loop with such a count that is still there had more tuples, more blocks, a second way out or a step other than 1.
78 of 247 functions with stepped values step something else in our first text; a rule for the first point alone reached 5 functions and needs the second one too, so it was taken back (one line in NEXT).

**99.5 An inner block reaches as far as the object that holds the address of its variable** (`rcil2c.scoped`, `through`; read). `GoptDeadStores` 1009cb80 (the work is done in `GdfRemoveDeadStores` 1009ea20 and `GdfInstrLiveDead` 100a0490) removes stores to a variable whose scope has ended (0x577 / 0x599), so a store the bytes still have proves that the scope goes on. Reach: 3 of 400 texts, causes 28 -> 26.

**99.6 The search over places** (`rc/rcplace.cs`, `rcplace.regs.cs`). Level 1 (`structure`): the steps at the wrong places, taken when they remove more places than they make. Level 2 (`settle`): every step that makes no new place, also order, registers and what the frame model proposes (`FrameWhy`:
`StackPack::StackPacking` 10091a70 asked backwards; `RC_PLACEFRAMES=0` off); fewer places come first, then fewer lines, because a right change can make more lines differ. When level 2 took a place away, level 1 gets another turn with the time that is left. A step that did nothing at any place waits until nothing else helps; then all are
asked once more (`RC_PLACELAZY=0` off). The runs of both codes (`rcrun.watch`) decode each instruction once: 42 ms instead of 111 for a text of a 1,234-byte function, results equal on 400 functions.
The taught allocator alone on 34 texts without a wrong place: 0 exact; 11 of them have no wrong register decision, 21 have 1 to 8. What is left there: order, frame, a constant in the instruction or in a register, single others.

**99.7 A constant that waits in a register for a later join** (`rc/rcalt.waits.cs`, `Lift.plainagain` in `rclow.b.cs`; `RC_WAITS=0` off, step kind `later`, `RCALT_later=0` off). `v = 0` at the end of a way, 300 lines behind the place where the register was cleared: `CmdIdentifyImmedCandidates`
10067bc0 makes a number a candidate of its own (it does not ask how many readers there are), and the copy into v is joined with it (`NColSubsumption` 1009ab40). The bytes then show one `xor r,r` far in front and nothing at the join. The text wrote the assignment at the `xor`.
- What tells the two places apart: `CleanSsaMdSubstConst` 1013f7e0 puts a register that is known to hold a number into every later `mov` and `cmp`, across blocks, 1- and 2-byte numbers too (these are no candidates of the allocator). One case is refused (`PpSsaMdSubstWorthIt` 10081ba0, read): a result whose only reader is a phi all of whose ways set the same. With the assignment in front there is one definition, known everywhere behind
  it. With the assignment at the join, the number is defined once per branch where both need it, a phi joins the two, and `CleanSsaCollectLocalInfo` 100671c0 knows nothing about a phi. `FgTryHeadMerge` 100b4540 pulls the two equal `xor` in front of the branch afterwards, so the bytes look the same there.
- In the first text (certain except for the refused case above, which is not tested for): a plain number is written while the register still holds it, and the register was set with 4 or 8 bytes. A 1- or 2-byte definition is merged with the old rest of the register (0x52a) and is not known either. 1 of 400 functions (0x141248ee0, 1,959 bytes, exact with it).
- Otherwise both places are possible: a step of the search. Offered in 87 of 400 functions of 900 to 2,000 bytes (129 places); applied alone it brings 14 nearer, none exact. Written everywhere without the condition: 41 texts change, 10 nearer, 11 further.
- Record: the list in front of `CleanSsa` 1007c5b0 (`PL_AT=0x1007c5b0 rc prelist`), small functions with one allocation and two branches: `new T`, `?:` and a plain `if` behave alike. Marks of the exception states also make the pass forget every register (`rc marks`: left in 3 of 416 known functions).

**99.4 Commands.** `marks OUT @LIST`: which exception marks are left in the list in front of `CleanSsa`. `kindtry OUT KIND @LIST FOLDER`: every step of one kind applied alone, lines before and after. `passwhy OUT SPECS.json @LIST FOLDER [MAX]`: every text compiled again with single routines of the compiler switched off; a cause that is gone was made by that routine on our side, its conditions name the source form (ranking only). `placekinds OUT @LIST FOLDER`: every cause with kind and instruction. `stuck OUT @LIST FOLDER`: for each place left how many steps remove it and at what price. `turns OUT @LIST FOLDER [steps]`: the stepped values of both codes. `second OUT @LIST FOLDER`: a second variable for a value the program keeps in two registers. `placekinds OUT @LIST FOLDER`: every cause with its kind,
for a load what stands between it and the last access to its place (`rc/rcrun.loads.cs`), and the instruction.

**99.8 The inliner undone from the program's own functions** (`rc/rcuninl.cs`, steps of the search, kind `body`; `RC_LIBRARY` names the folder, `rc rcuninl index FOLDER` makes its index). `ExamineInlinee` 100bb180 (read): walks every instruction of the expanded function; an argument that is a calculated value or a place in memory loses its substitute at the second reading, and any argument does when an instruction changes one of its leaves. `ActualsToFormals` 10060930 then makes a variable without a name for it, calculated from the last argument to the first. So `f(&x->member)` leaves a pointer that a flat text does not have. A parameter the body writes, or whose address it takes, loses its substitute as well.
- Evidence: a function the compiler expanded often stands alone in the program too. Its body, lifted by itself, is looked for as a run of lines in the big text: same shapes, the same variables in the same places, one shift of the offsets per pointer. The run becomes the call of a `__forceinline` function with that body, so the compiler itself decides which arguments become variables.
- Not taken when: a local variable of the body is used outside the run, a shifted pointer is changed or used without an offset, the result is a call, a name has another declaration.
- Pieces that recur without a standalone function are no proof (622 places against known lists: 189 nearer, 322 further).
- Not verified in the code: that the source really called this function there; a body with the same lines gives a text as near as before in 97 of 103.
- Several functions can have the same lines at different offsets of a larger object. Taken is the one whose object begins lowest: with any other the argument points in front of the member (10 texts further away before, 4 since).

**99.9 Steps for values the finished code no longer shows** (`rc/rcalt.homed.cs`, `rcalt.fresh.cs`, `rcalt.load16.cs`; steps of the search, kind `home`, `RCALT_home=0` off): a variable with a frame place that also sits in a register is read from its place (`RewriteAsGlobregs` 100e1f70, `CmdInsertExit` 10186800: a store behind the last definition in a block, when the place is still needed there or the variable is marked); `new T(..)` as `p ? T(p) : 0` and 16-byte loads and stores as intrinsics (both seen in lists of small probes, not verified in the code). `rcvars.points` (three neighbouring floats through a pointer to the member) is only reachable through `formtry`. `listgap OUT @LIST FOLDER` prints both lists in front of `NColor` 10066390, ours and the known one.

**99.10 Level 2 after review 4** (30 December, evening; `rc/rcplace.regs.cs`, c576).
- When every decision of the allocator is right already (`model/ColorWhy.cs` asked through NColor 10066390), it is not asked again: the lines that differ decide (order, frame, width). One round of a 1,034-byte function: 13 s instead of 95.
- When no single step helps, two at once are tried, from the 24 steps that change the code and cost least (48 when the lines decide); `RC_PAIRS=0` off, `RC_PAIRED=n` for another number.
- The questions to the models of the inliner (`rcinl2`, ActualsToFormals 10060930) and of copies (`rccopy2`) belong to the steps of level 2 too.
- An error inside a step ends that step, not the function; `lost: ..` at the end of a function's log says how many answers are missing and where.
- Level 1 does not test whether a step keeps what the text does: a text that calculates something else has places the program does not have, and is refused by them.

## 100. The stack frame per border, the start of the walk, and very big functions (30 and 31 December)

**100.1 What bounds the local area** (`rcframe.cells`). Compared with the frames of 360 known functions in front of `StackPack::StackPacking` 10091a70 (command `frames`):
- `MdmGenProlog` 10092c80 puts the frame register's `lea` behind the pushes and in front of `sub rsp`. It is no address of an object. It was counted as one in 68 of 388 functions, in 54 of them inside the area.
- The address of the thread's block that the register allocator put on the stack (`Lift.threads`) is an element among the others and does not end the area (23 functions).

**100.2 Every border between two cells is a choice of its own** (`rcframe.fit`, argument `border`; `Lift.borders`, option `c@PLACE`; `RC_BORDERS=0` off). The layouts `StackPacking` could have made are listed whole up to 25 (`RC_LAYOUTS`; 5 before). With more cells the list is never complete: of 90 frames whose true cut was missing most had a full list of 60.
Then each border gets its own choice, first those about which the first 60 layouts disagree. The bytes of the compiled text decide.
- With the borders of the source given, a layout exists in 262 of 278 known functions. The other 16 mostly hold objects of several sizes in one place; the order of sizes is broken there. Not solved.
- In functions with exception states the objects come from the cleanup code; whole cuts are open choices there (24 of 28 start nearer over all choices, 8 of them with a cut).

**100.3 Where the walk begins** (`rcplace.begin`; `RC_BEGIN=0` off). The search over places began with the plain first text and never asked the lifter's own open choices (`rcread.lifted`). Now all of them are tried against the bytes; the text with the fewest wrong calculations, then the fewest differing rows, is the start.

**100.4 The ends of a jump table** (`rclow.d.cs`, option `swkept`). `SwTidyCases` 10165660 and `SwJumpTable` 101662b0 make the table from the smallest to the largest case left, so its first and last entry are cases of the source also when they lead to the default. An entry in the middle that leads there proves nothing.

**100.5 One change at every copy of an inlined piece** (`rc/rcplace.copies.cs`; `RC_COPIES=0` off; command `copies`). Steps that change the same shape of lines at several places are also asked together. For functions above 4 KB: of 34 texts 13 have a quarter or more of their statements in pieces that stand three times or more.
In functions up to 2,000 bytes it made 2 of 12 nearer and 3 worse and none exact.

**100.6 Jump tables in the comparison of calculations** (`rc/rcrun.partners.cs`): the ways of a table are numbered by its entries, not by its targets, so two entries with one target are compared as two. The number of runs grows with the size (one per 16 bytes, at least 400). Not solved: the byte table of a two-step jump gives false places when a run is forced past the bounds test.

**100.7 A value stored into the frame directly behind its calculation** (`rcalt.placed`, off by default since it brought nothing on 62 near functions, five exact with and without it; `RC_PLACED=1` or the lifter's option `placed=1` on; the step back is `rcalt.parted`). When every reader of the value can be moved behind the store, the variable is the frame variable
itself: a register variable that is written to its place at its only definition would need the store as a statement of its own. Compared with the lists of known sources (`homeplace`, 103 places): nearer 73, the same 21, further 9. First texts of 400 functions of 900 to 2,000 bytes: 22 exact with and without. Level 2 on
the 62 nearest: 5 exact with and without, 3 nearer, 5 further.

## 101. C++ from the true first list: what expanded functions do to the order (31 December, `rc/rcil2c.cs`, `rcil2c.stagea.cs`)

Rules of the outermost link (letter A of `docs/BACKWARD.md`): only for lists that come from the compiler (`F.low` is off). Test set: 287 known functions above 900 bytes. Two comparisons are used: `levels` (which calculations, not their order) and `whatif ADDR lists` (every instruction, in order, with types and memory marks).

**101.1 A value that comes out of an expanded function has its operands from right to left.** `SubstituteReturnExpr` 10191ac0 puts the returned value in the place of the call and hands its tree to `MoveExpr` 100b8d10. That one goes through the operands of an instruction from left to right and puts each one's calculation in front of the
one before. The parts of an address in memory stand behind the other operand in that list. So `T& operator[](int i) { return m_data[i]; }` gives the base first and the index second (`ix`, `ixc`), and the same with an array inside the object gives the index first (probe: `levels rows FILE.cpp`). Written: a function of the whole element in the first case, 101.2 in the second.

**101.2 An address handed to an expanded function is calculated where the function reads its parameter.** `RewriteFormals` 100b99e0 puts it directly in front of the reading instruction. A member at offset 0 that is not folded (`x + 0`) shows such a parameter. When something else is calculated in the same statement, the statement as a whole is
written as the function (`inner`; `RC_INNER=0` off). Not possible for an address that is read from memory: the function's own store or call would keep it in a variable (`ExamineInlinee` 100bb180, `InstrKills` 100bb710); not for a result of 16 bytes, which comes back through memory.

**101.3 A store whose value is calculated in front of its address** (`behind`, `st`): value and address are two parameters of a small function; `RewriteFormals` takes sources first, then destinations. Only for values without memory, calls, variables whose address is known, and with one calculated operand per instruction.

**101.4 A square root or `fabs` is the value of a function of its own** (`given`), when its argument reads memory: the intrinsic between a parameter and the end of the statement would keep the parameter in a variable (`InstrKills` 100bb710).

**101.5 Calls.** The type of a result nobody reads stays in the instruction (a constructor gives back `this`). A callee whose body stands in front in the same file leaves out the marks for memory it does not read or write; the printer gives it a small body with the same marks (`marks`; seen in a probe, not verified in the code).

**101.6 Result.** Lists equal in every instruction: 37 of 71 on 30 December, 55 with these rules. Exact code from the true first list: 146 of 287 before, 149 without 101.5.

**101.7 What equal lists still leave open** (`whatif ADDR min`, 50 functions with an equal list): the numbers of the variables 31, the tables of the alias pass 7, whether a variable has a name 7, nothing 3, no answer 2. The parts of a sum are ordered by a hash made of the variables' numbers (`FactCanonSort` 100ac2c0), and new variables take
their numbers from the ones the inliner gave back. `numbers` puts 0 to 32 unused variables in front of a text: the code changes in 35 of 69 of these functions and one more is exact. In 62 texts read from bytes it changes in 4 and none is nearer, so it is no step of the search.

**101.8 Arguments behind `...`** (`rc/rcdec.cs` `carried`, `RC_CARRIED=0` off; census `scripts/lostargs.cs`): the compiler leaves no value that nobody reads (LgoDeadCode 1007bb90, GdfRemoveDeadStores 1009ea20).  So a value that a move puts into an argument
register and that nothing reads before the next call is an argument of that call.  For a function with `...` the reader only looked in the block of the call; an argument that is chosen by a condition (`f(buf, n, fmt, c ? a : b)`, `switch`) is made in the blocks in front.  Now it counts when
every way to the call writes the register behind the last call and nothing reads it on the way.  Of 7,845 calls in 400 functions of 900 to 2,000 bytes two were short of such an argument; for the other kinds of calls `rclow.arity` finds them.

**101.9 Limits of the search** (`rc/rcplace.cs`): `RC_BEGINSECS` (60) ends the trial of the lifter's open choices (one lift of a large function can take a minute); `RC_SETTLEMAX` (4): registers, frame and order are only asked when at most that many calculations are still wrong.

**101.10 A text of the search has to do what the program does** (`rcplace.Work.sound`). Before a text is taken, the runs of `rcrun.Against` check that it still gives the same stores and results for the same inputs; a text that does not is refused and counted in the log. A step that only lowers the number
of differing lines and changes the meaning is not a step towards the source.

**101.11 Many questions to the register allocator in one run of the compiler** (`rchidden.asks`, `rcplace.verdicts`; `RC_SINGLY=1`: one run for each). Every text stands in a namespace of its own, as in `rcbatch.objects`; the model is asked at each entry of NColor 10066390, the function is known by its name; no listing is written, and
the compiler is ended when the last function has answered. The part of NColor in front of the decisions (lifetimes, ranges, priorities) is calculated once for the free and the taught run (`NColor.front`, `rest`). A list that was judged before gives the same answer (`digest`: instructions, operands, types and marks of the
symbols, counted by first appearance; `RC_REUSE=0` off). On two functions (953 and 943 bytes) all 101 answers are the same as one by one; a question costs 57 and 65 ms, before about 170. Test: `rc asktest ADDR FOLDER [N]`.

**101.12 Which steps are asked first** (`rcplace.registers`). The steps at the values the allocator model names as wrong are asked before all others, and when one of them lowers the cost it is taken at once. Rounds of 500 questions without a change were what ended the search on the near functions; with 101.11 and this order most of them
end because no step helps any more.

**101.13 Which models are asked in level 2.** Register allocator and stack frame. The models of the inliner and of copies (`InlineWhy`, `CopyWhy`) cost 17 s for each new text and none of their answers was taken in 154 runs on near functions, so they are asked in level 1 only (`RC_LATEMODELS=1`: in both).

**101.14 A call may have changed memory** (`rc/rcrun.cs`, `EPOCH`; `RC_EPOCH=0` off). In the made-up memory of the comparison every place outside the function's own frame gets a new value at each call. Before, a load behind a call gave the same value as the one in front of it, so a text
that read a member too early or too late counted as right. 62 near functions: 165 wrong calculations of their own before, 183 now, 31 functions without one before, 28 now. No false place on an exact text.

**101.15 A value nobody reads** (`rc/rcil2c.cs` `diamond`): a nameless value that both arms of a condition set and no statement reads (the result of `new T(..)` that the source drops) is written as `c ? a : 0;`. Written as `if`/`else` with a variable it stays a variable of the list, because
GoptSingleUseCopyProp 1010c770 only moves a value to a reader.

**101.16 Which habits of the reader's texts change the code** (bench over 276 functions above 900 bytes whose text from the true first list is exact; one habit at a time is applied to the whole text, both texts are compiled and compared byte by byte):

| Written the reader's way | Functions with such places | Other code |
|---|---:|---:|
| objects (structs, class instances) declared at the top of the function, not in their block | 157 | 69 |
| helper functions written out, each parameter a variable | 135 | 18 |
| helper functions written out, a simple argument in place of the parameter | 135 | 20 |
| scalar variables declared at the top | 238 | 15 |
| address of a member as a sum | 255 | 17 |
| `(void)` lines left out | 217 | 15 |
| `(u8)x == 0` as a signed test | 153 | 3 |
| a value set once written into the next statement | 48 | 4 |
| `for` as a test with the start value, start, `do` .. `while` (what the machine code shows) | 104 | 88 |
| `for` as `if` with the same test and `do` .. `while` | 116 | 49 |
| `while` as `if` with the same test and `do` .. `while` | 61 | 17 |
| a variable for every repeated calculation | 240 | 123 |
| a variable for every repeated load | 119 | 81 |
| a value's own variable replaced by the expression at every use | 85 | 39 |
| the same for a loaded value | 47 | 9 |
| the arms of `if` / `else` exchanged | 170 | 148 |
| `a && b` as two tests | 118 | 0 |

The first row is the decision that counts most: the block of an object decides which objects share a stack place (`StackPack::colorElemental` 10052ec0, `ComputeLocalLiveness` 100d4540). (The parameters of helpers were first counted with 69 of 135; the tool had written `P a0 = a0;`, which reads itself. With names of their own it is 18.)
Two objects with places of their own do not have to live in one block: the optimizer moves a read behind the end of a block (101.17), then both live although their blocks never meet. The step `scope` had put such two into a common block, so the text of the source was never offered.
The steps `own scopes` (`rcread.scope`, own) give every object the block that holds its uses and nothing more. On 16 known big texts whose objects had all been moved to the top, one such step brings back the code of all 16; level 2 with the old rule needed its 60 s and brought back 8.
As a default of the first text (`RC_SCOPED=own`) it changes 50 of 400, 18 nearer and 32 further, because the blocks and objects of a first text are not the source's yet. So it stays a step, and `rcplace.divided` asks the frame of the finished code for each object.

**101.17 Several objects in one place of the frame** (`rc/rcalt.parts.cs` `parted`, `rc/rcplace.parts.cs` `divided`; `RC_DIVIDED=0` off; test `rc divide`). ColorStackElements 100e1b40 goes through the elements in ascending size; colorElemental 10052ec0 lets one join a place when it is at most twice as large as the place and
never lives together with one that is there (StackPack::ComputeLocalLiveness 100d4540). An object declared at the top lives together with all others. So the bytes show one place that is filled, read and filled again. The uses are divided by liveness: a stored member ends the need for its bytes; an address handed to a call begins an
object when the last use was a read, when it is the first argument and the last use was a later argument, or when it is the call that filled the object first; a lone last call is the destructor of the object in front of it; an address in a pointer variable counts as a use at each use of the pointer. Each object, what is left of the
variable too, stands in its smallest block. Whether two objects are possible is asked of the compiler: in `{ T a; f(&a); x = a.m; } { T b; f(&b); y = b.m; }` the read of `a.m` goes behind the second call when `x` is used once (the block of `a` is over, the call cannot touch it), both live at once and get two places (probes, 31 December;
which routine moves the read: not verified in the code). So the division stays only where the uses of frame places are as right as before.
Besides the ways by liveness there is one by the blocks alone: one object for each of several blocks that do not contain each other (a block that reads what the one in front of it has filled belongs to it), because nothing in the bytes tells whether a call reads what it is given. On 8 known big texts in which several objects had been written as one, one step brings back the code
of 7; level 2 without these ways brought back 1 of 16. On 232 starting texts 71 are divided, 18 nearer, none further; in the 63 of them with a known frame the number of objects is the true one in 21 instead of 9, and 23 instead of 11 of 88 shared places hold the right objects.

**101.18 A member of a struct in a register is a class of its own.** NColPrioritizeCandidates 10184d70 serves a value of a class type in front of all whole numbers. Texts with such a struct written as loose variables: 21 of 30 have other registers or another order, the number of instructions is the same. With each member as a struct of
one member 28 of 30 are identical, so it is one yes/no for each variable, and the step `object v` is enough.

**101.19 One variable for an expression that is written several times** (`rc/rcalt.values.cs`, kind "value"). The other side of `direct`: GoptCommonSubExpression 101565b0 gives equal calculations one value, but a variable of the source is a symbol of its own: it has a priority of its own in NColPrioritizeCandidates 10184d70, and it is
there at every use, also where the pass would calculate again (GoptCheckTooCheapCse 10111310). The bytes do not say which of both the source had, so each expression has both forms as options. The steps: all repeated calculations, all repeated expressions with loads, and one expression over some of the places that follow each other. Repair bench
(16 known big texts whose own variables had been written out, level 2 alone, 60 s): 2 of 16 restored without the steps, 8 with them. The opposite steps ("written out": all joined values, the calculations, the loads, the ones of one shape, single ones): 10 of 10 texts with every
repeated calculation in a variable restored (3 of 10 with single steps only), 7 of 13 with every repeated load. In both directions the expression has to keep its value from the definition to the last use (`steady`): no operand written between, and when a use lies in a loop, not in the whole loop, its test included. In 232 starting texts 1,466 variables with a
calculation and 613 with a load are used more than once (median 6 a function).

**101.20 The loop form** (`rcloop.natural`, `rcloop.forced`; census `rc loopwhy @LIST FOLDER`). In 232 starting texts of functions above 900 bytes 313 loops stay `do` .. `while`: 125 show no counter (reference counts, lock loops and walks over chains among them, which are `do` loops in the source's helpers), 99 in 54 functions are counted loops that the
inverse of LoptCountedLoop 10157900 and LoptStrengthReduce 1015e900 refuses for want of evidence: a value or a load between the copied test (LgZtripTest1 100496c0) and the loop, statements behind the loop inside its guard, a count that is a sign or zero extension without an address that shows the index. A refusal is no proof of the other
form, so the counted loop is now offered as an option for each of them (57 loops in 29 functions; "count" steps existed for 49 functions).

**101.21 The judge of level 2 on right texts** (`model/ColorTaught.cs`; test `rc judged OUT @LIST FOLDER`). The taught allocator gives every value the register of the machine code as soon as the model has said which one it would take. On 200 known texts with the right code it named 237 of 13,046 decisions wrong, in 67 texts. The cause: the allocator asks for a
whole live range first and divides it afterwards (NColSplitRegion 10222880), so the machine code has several registers for one question. A value that has the machine code's registers at every instruction in the run without teaching is right now, as long as no decision before it was changed. After that: 0 of 13,046. Level 2 compares the number of wrong
calculations first and the allocator's cost second.

**101.22 The line of an instruction is lost in Schedule** (`rchidden.lines`, used by `rcread.places`; `RC_LINES=0`: as before). Level 1 asks the steps on the lines and variables of the wrong instructions, so it has to know which line an instruction comes from. Schedule 100bf7e0 walks over each block it has
scheduled and gives every instruction whose line is lower than that of the one in front of it the line of the one in front (both in the same expanded function), so that the line table never goes backwards. Behind it neither the object nor the compiler's own list says the right line any more. In a function
of 960 bytes this concerned 22 of 234 instructions; the wrong one among them stood under the next statement, and the step on its own variable was never asked in 1,993 texts. The lines are now read in front of NColor 10066390, by instruction, and looked up again at the entry of EncodeFunction 100c0a30.

**101.23 Steps that belong to no line** (`rcplace.solve`, `RC_EVERY=0`: as before; test `rc filterloss OUT @LIST FOLDER`). The type of a parameter, the width of the result and one form for all floats of a function change no line of the wrong instruction. When none of the steps at the places helps, every
step there is gets asked once, before combinations are tried. `filterloss` judges every step on a text and names the helpful ones that level 1 would not have asked: on 7 stuck texts there were some in 2 (9 wrong calculations to 2, 3 to 2).

**101.24 The stack frame as a judge** (`rc/rcplace.frame.cs` `misplaced`; weight `RC_FRAMECOST`, 0.5 for each wrong place). Level 2 asked only the allocator, which knows nothing of the frame: a wrong frame counted as a few differing lines. Counted now, from the bytes alone: the places of our frame in the
order they lie, measured from the stack pointer at entry, against the places the program uses at the same instructions. Every change of the distance from one place to the next is one decision of StackPack::StackPacking 10091a70 or MdmCalculateFrameInfo 1006c4c0 (an object more or less, another size, another
order); so is a place of ours that the program has in two, and two of ours that it has in one. The same instruction with the same place a few lines away is order, not frame. Of 57 near functions that were not exact the frame was wrong in 21, in 5 of them with every register right.

**101.25 Steps in stages** (`rcplace.registers`). One round of level 2 compiled every step (about 1,000 for a function of 1,100 bytes, 40 ms each) and asked the allocator about the ones at the wrong values (95 ms each): 59 seconds. Now the steps that change every copy of a piece, the ones at the wrong
decisions and, when the frame is wrong, the ones about objects come first, among them the ones that change the finished code before the ones that do not; the rest is asked only when nothing so far takes a wrong decision away or lowers the cost by a tenth. Repair bench (known big texts, 60 s each): all
three properties of the objects destroyed at once 18 of 20 restored (16 before).
Within the first two stages a round ends at the first clear gain (`RC_FIRST=0`: all are asked first): the same results on ten texts, fewer questions.

**101.26 Objects that are only right together** (`model/ColorWhy.cs` `follow`, `rc/rcobjs.cs`, steps "objects chain ..."). NColPrioritizeCandidates 10184d70 serves every value of a class type in front of all whole numbers, by its own rules among themselves. Making one variable an object therefore moves it past all
others, and it takes the register that another value had: with two objects in the source, each single step makes the registers no better, and a search that wants a gain from every step stops. The model says who is in the way: at the first wrong decision these can stand in the way: the values that hold the taken register in the
machine code and are served later (each may be an object), an object of ours that took the wanted register (it is none), and the value itself, when it is right already but has to be served earlier. `follow` is a best-first search over sets of such changes (the set with the most right decisions first), at most six names and 160 runs of the allocator model, no compiler run. The priority itself: for a value in one block N minus its length; for one over several blocks the sum over
its blocks of 8 x appearances x (registers + 4 - values alive there), and minus the values alive for a block it only passes. Example of 1,034 bytes: 732 single steps and the pairs had not helped; the chain names both objects of the source at once. The address of a thread variable is calculated on the line of the
variable it is read into and had carried its name too; the value written last on a line is the variable now. Test: `rc objwhy ADDR text=FILE` (field "chains"), `rc prios ADDR FOLDER` prints the priorities of our text beside the ones of a known source.

**101.27 A pointer that is tested twice** (`rc/rcalt.tested.cs`, kind "tested"). A library's pointer class assigns with `if (ptr != p) { T* old = ptr; ptr = p; if (old) old->Release(); }`. With p = 0 the second test is settled, and the finished code does not show it. It is still there in front of NColor 10066390 (which
later routine removes it: not verified in the code), with one more block, one more variable and one more use, and it changes the order in which the constants of the function get their registers. When both tests ask the same variable, GoptConstantFoldCompareBlk 101119f0 settles the second one early and the form is lost; it stays
when the first test asks the member itself and the variable is read behind it, as the operator does. Steps: the second test with the same variable, with a second one, and "read again" as in the library, single and all at once. In 29 of 364 big known functions the source has more such tests than our text; offered in 10 of 100
starting texts. The last two lines of the example above.

**101.28 A stored 0.0f that is a whole number** (`rcread.wholes`, "zeros whole"). GrgAvoidFpConstantLoads 1016ad10 stores a float constant as a number unless the function has it in a register already; a whole 0 is stored from an integer register. A member that is a float elsewhere is then a union in the source. 51 of 232
starting texts have such a store; one function of 932 bytes was four lines away for it alone.

**101.29 A variable that is a frame object** (`rc/rcalt.same.cs` `asplace`, kind "same", steps "home V is S"). A value whose address is handed out lives in the frame; RewriteAsGlobregs 100e1f70 keeps it in a register between two calls, with an enter load (0x518) behind each call that may have changed it, and CmdInsertExit 10186800
puts an exit store behind a definition whose place is read later. The finished code shows both like ordinary loads and stores, and the lifter writes a second variable. For NColor 10066390 that is one candidate more. The rule: V and S are equal behind `V = S` and behind `S = V` until one of them is written; a read of V that is
reached only by equal states may read S; when no reader of V is left, V goes. `homed` (99.9) knew a single store only. Counted on 76 near texts: the source has more such enter loads in 25 functions, our text in 4. Measured on 232 starting texts above 900 bytes: offered in 112; of 401 steps 51 bring the list in front of
the allocator nearer to the known source's, 20 further.

**101.30 The block of an object ends behind its last use** (`rc/rcalt.same.cs` `closed`, kind "close"; the block itself `rcinl2.inner`). A call's alias sets hold an address-taken object as long as its block is open (24.3). Two decisions hang on it: a call at the end becomes a jump only without such an object in its set
(LoCheckCallRetToJmp 1016cfe0), and an object of a later block may take its place in the frame (StackPack::ColorStackElements 100e1b40). `rcread.ended` keeps the block open up to the return when the value read from the object last is used behind a call; in an expanded function the block ends earlier. Before this step the
search reached the same jump with a `__restrict` pointer, which changes the registers. Measured on the same 232 texts: offered in 186, best step nearer in 23, further in 3. `rc callsets ADDR text=FILE` prints which objects of the frame each call can reach.

**101.31 Moves of single calculations inside the allocator's model** (`model/ColorNudge.cs`, `rc nudged`; written as C++ in `rc/rcnudge.cs`, `rc nudgec`). Schedule 100bf7e0 sorts each block anew, so the order of calculations in the list in front of NColor 10066390 is not in the bytes; only the registers show it. One instruction of that list is moved a few places where nothing depends on the order, and every decision is judged again by the taught allocator. On 25 near texts: 86 wrong decisions to 50, none left in 6. Written as C++ (the statement moved, a part named in front, the other line's value calculated inside) it gives 72 to 71 and no exact function: the compiler puts a moved calculation back, the order the model wants belongs to another source form. Not a step of the search; a diagnosis.

**101.32 Level 2 takes a text with up to two wrong calculations more** (`rc/rcplace.regs.cs` `fits`) when at most a quarter of the differing lines is left and the allocator's cost falls; the next round has the steps that take the two away.

**102.1 The union mark of a member access (printer, letter A)** (`rc/rcil2c.cs` `place`, helper `at0`, option `RCPR_at0`). RdrOpField 100b86e0 calls RdrSetUnionAccess 100b8920 when the front end's field node has flag 0x4000; for a plain variable the leaf flag 0x40000 is then copied from bit 6 of the variable's FE+0x3f, behind a calculated address it is set always, and copies and sums hand it on (ch02 02.3.8, read). The marked load loses its alias set "floats only" / "pointers only" (RdrFinalCleanup 100debc0). **Probes** (`runs/low/claude/mprobe/m1.cpp` to `m3.cpp`, `rc markprobe`): `v.m` of a local struct, class or one-member struct is marked on every access; `p->m`, a member reached through a reference variable or through an inlined method's `this` is not; `(&v)->m` is folded back to `v.m` and marked; `at0(v).m` (an inline function that returns its argument by reference) is not marked, takes no address and gives the same tuples; a union reached through `at0` spreads the mark to temporaries and takes the address. The front end's part (which accesses get node flag 0x4000) is known from the probes only, not from c1's code. The older note "mostly none" for plain variables was wrong: struct locals carry the bit. Measured: on the 115 known big functions whose first lists print the same lines, the source's lists have 1,247 marked leaves, ours 7,764 (`rc markdiff`). The printer now writes an access of a local without the mark as `at0(v).m` in every list the compiler made (since review 6; not in the reader's lifted lists, which carry no marks, so the reader is unchanged; globals and parameters were not probed and keep `v.m`). Layer A on 630 big known functions (`levels`, `RC_LVONLY=A`): 276 to 285 exact, 23 gained, 14 lost; in the lost ones the marks now agree exactly and something else of the inlined helper changes the code (a temporary becomes a register candidate, `rcfork`: `reg = t2` in front of the use). Open: a form without an inlined helper. Control in one build (c781, review 7): rule on 287, off 276 of 603 (23 gained, 12 lost).

**102.2 Callees the source compiled before the function** (not built). ItfBuildCallInterf 100d0d40: a callee is known when the call graph exists, it is a function of this file whose body was compiled before (SSGetIsBottomUpSafe 10197eb0, summary with the bit vector of parameters read through); then an argument escapes only by the summary's "does not escape" bits, and the call reads and writes only what the summary names; an unknown callee lets every argument escape and touches the worst set (ch05 05.7.14). Our texts declare every callee extern. Asked of the compiler: with SSGetIsBottomUpSafe answering 0 (`RC_CLPATCH=10197eb0=31C0C3`) the source's own compile equals ours in 3 of 40 known big functions whose first lists print the same lines (0 without the patch; `rc nobu`). The sign in the bytes, a value kept in a volatile register across a direct call, is rare (at most 18 of 394 big functions, `runs/low/claude/kcall.py`).

**Corrections after review 7 (31 December 2026).** The review-6 comment in `rcplace.cs` stood inside a code line and turned the `RC_SETTLE=1` branch behind it into a comment: moved to its own line. Step "close all" closed the objects that "close v" leaves alone: both now use the same filtered list. With `RC_PROG` the reader no longer falls back to the debug file's size of a function the program table does not have (an error instead); the debug record still gives prototypes. Program pass (`rc/rcprog.cs`): `repz ret` ends a function (12,964 game functions were a byte too long, 735 swallowed their neighbour); a tail jump through an import slot is no stub (897 false stubs cut 394 functions short); pieces of exception handling without a record of their own are functions of their owner, and a funclet's record does not take over its parent's pieces; the `__try` tables are found through the handler's stub; texts of 64 characters and more; calls through a pointer in memory are counted; operands are classed after all functions are known.

**102.5 The flow of the printed text (printer, letter A; agent "flow", merged 31 December 2026; `rc/rcil2c.cs`, `rc/rcil2c.sw.cs`).** Eight rules, each with an option `RCPR_<name>`:
- **orjoin** (in `early()`): the second test of `if (a || b) A else B`, which the order walk (FgChangeNextToDFOEx 10107f80), FgBreakFallThrough 101070e0 and FgFlowOpts 100b6600 rule 3 (FgJumpInvert 10048620) leave looking like a written `if (R) goto`, is the end of an `||` when an earlier test of its run (not turned itself) jumps to the same label and that label has a forward jump 0x103 in front of it (that guard was added after a counterexample: argued, not read).
- **listorder** (in `block()`): the arms of an if / else stay in list order also behind a jump 0x103; premise (the walk gives a list in its own order back unchanged, rc_passes 22.3) checked on samples, not verified in the code.
- **elsearm** (in `early()`): `brT c -> A; goto B` where A is reached from this test alone and the code in front of A jumps over it is an if / else (the compare chain of a switch, SwSelectType 10165a40 / SwLinearSearch 10164fd0, and others; FgFlowOpts rule 1, FgMergeBlock 100b71c0, FgChangeSink 100b7280).
- **casenop** (in `bodied()`): SwTidyCases 10165660 drops a case whose first instruction jumps where the default's jump leads (ch02 02.4.4); such a case is printed `case k: nop_();`. Probe `runs/low/flow_probe/g3.cpp`.
- **innertop** (in `loop()` / `block()`): labels of loops standing together are split; those behind the target of the last jump back begin the body as tops of inner loops (FgCantCoalesceLabel 100b2e60 keeps labels of classes 0, 5, 6, 7, 0xc, 'Z' apart while TLS+0xdca8 is set; which loop form gets which class: seen in the label records, not verified in the code).
- **deadend**, **headexit**, **dobreak**: OFF unless `RCPR_<name>=1` (review 7: dobreak made 15 first lists worse and gained nothing, its test compares places and cannot tell one label from two; deadend and headexit were fitted to one function and made its code further away).
Measured on the merged build (`levels`, layer A, the 70 big known functions whose printed text the rules change; all other texts stay the same): 28 exact with all rules off, 34 with the defaults, 0 lost (gains from orjoin, listorder, elsearm, casenop, innertop). Flow differences on 58 functions (`flowdiff`): 192 stretches to 86. The reader's first texts of the 400 big look functions: see the loss check of the commit.

**102.12 Review 13 (1 January 2027, evening; runs/low/review13/report.md).** (a) **Static wrappers** (`rc/rctu.cs`): a callee's extern "C" declaration goes only where its static wrapper was written; a caller that passes other arguments or drops the result keeps the declaration (kl.cpp k8, k10 no longer fail to compile with RC_KNOWN). (b) **Results and kept registers** (`rc/rcfn.cs` kept): the scratch registers kept across a call of a function of the binary are those its code does not write, rax and xmm0 included when it writes neither: a callee without result (LoAddCallScratchRegs 100be5f0, 13.53 gives the call the callee's own set; the review's probes cs.cpp cs2, kl2.cpp m3 keep a pointer in rax across a `void` callee). The call then gives no result and rax keeps its value (`rc/rcsem.cs` i_call, `rc/rclow.b.cs` reaching definitions). (c) **Whether the code behind the call relies on it** (`rcfn.carries`): both sides of a conditional jump (k1b: a read on the taken side), up to 96 instructions, and the next call or tail jump when the callee's own scan reads the kept register (k2: a kept register handed on as an argument). (d) **What a callee writes** (`rcfn.kills`): a call back into the function adds nothing (a recursive callee, k6); a jump back with nothing ahead ends the function and a tail jump backwards is a tail jump (m1: the decode ran on into the next function); a jump through a switch table stays inside the function's bytes (k4). Mutual recursion can leave a set too small: not checked. (e) **Parameters read behind a known callee** (`rc/rcsig.cs` live_in): a call of a function of the binary writes only its kill set there (k9 read `*(s4*)0` for a parameter). (f) **No argument that is kept** (`rc/rcdec.cs` _call_args): a register the callee leaves alone that the code behind the call reads was loaded to be kept, not for the callee (k6: `mov rdx, rcx; call rec; add eax, [rdx+4]` is no second argument). (g) **1-byte subscripts** (`rc/rcloop.product.cs` unjoined): only an access of one byte becomes `a[i]` for a step of one (finding by reading). (h) **Probe images**: data stubs of 64 KB (an array of 1,500 ints ran into the next stub); `rcprog build` reads the project's DLL only when that file is the one given. (i) **Which callees were known** (`rc/rclow.b.cs`, `rc/rctu.cs`): a callee is marked known whenever the code behind its call relies on its register set on any way on (not only in the call's own block), `xor r, r` counts as a write there, and the return is no reason (whether the function has a result is decided later); the callees of a function of the same file include its tail jumps; the callees of a callee the caller relies on are static as well, because the set of a call to an unknown function is every scratch register, so the callee's own set was narrow only when its callees were known (kl.cpp k5, kl2.cpp m1: `tj` jumps on to `divr`); a caller that drops the result keeps the callee's own result type in the wrapper (k8). (j) **Stack arguments of a tail jump** (`rc/rcsem.cs` _call, `rc/rcdec.cs` slot, `rc/rclow.cs` signature; option RC_TAILARGS=0 off): LoCheckCallRetToJmp 1016cfe0 (ch20 20.45 step 2) lets a call with more than 0x20 bytes of arguments become a jump only with a store of each stack argument into the caller's own parameter slot, or a callee known not to read it; the caller's own parameter handed on in its own place leaves no instruction at all (the store of a slot into itself). The arguments from the fifth on are read from the caller's parameter slots as they stand at the jump (probe runs/low/claude/leafold/t5.cpp: tf1, tf3 exact, 2 rows before; tf2, tf4 with a stored argument exact or by the search). Which later step removes the self-store: not verified in the code. With the program pass on c890: kl.cpp 20 of 24 exact in the first text, kl2.cpp 10 of 11, cs.cpp 6 of 7; left: a recursive callee (k6: the member's self-call goes to its inlined body, not to its wrapper), a kept register handed on to a callee the probe image gives no body (k2, k2b), cs2 and m3 (2 rows after the search). A parameter's home with an escaping upper half (so.cpp s7) stays a wrong meaning: noted. (k) **rax across a callee** (c890, undone in c891): keeping rax and xmm0 across a callee whose decoded code writes neither cost 46 of the 400 big look functions (a call's bool result read as `0 != 0`): a callee with a part elsewhere or a shared end is not seen whole, and a read of rax behind a call is its result, no sign of reliance. rax and xmm0 are never kept; the compiler's keeping a value in rax across a callee without result (cs2) is not reversed. (l) **Vectors built from their elements** (`rc/rcvecset.cs`, option vset): CgiMMCombineArgsUsingUnpack 1014cba0 (ch13 13.81 step 4) puts each element of `_mm_set_ps`, `_mm_set_epi32`, `_mm_set_pd` into an xmm temporary of its own in argument order and joins them pairwise, e3 = unpck e3, e1; e2 = unpck e2, e0; result = unpck e3, e2 (two elements: unpck e1, e0); `_mm_setr_..` reverses the elements first and needs no form of its own. The reader's unpack tree over elements (a parameter in an xmm register, `_mm_set_ss`, `_mm_set_sd`, `_mm_cvtsi32_si128`) is written as the set; a parameter in an xmm register read as a vector is the float or double it was handed over as, since the calling convention hands a vector over by address; a pair of two constants is one static constant of the file (13.81 step 4), its elements read from read-only data. Probe runs/low/claude/leafold/vj.cpp: j4, j4r, j4i, j2d, j4c exact in the first text (4 to 10 rows before), 11 of 11; a parameter used as a scalar beside the set keeps its float type. (m) **Fills of floats and nested fills** (`rc/rcloop.fill.cs` blocks): LoptGenerateBlockMoveInit 10157e20 fills a float through its bits (stored and loaded as a whole number of its size), which the reader prints as a variable whose only definition is the float put into its bytes: that float is the element; the overflow mask of the length may wrap a parameter with its extension; around an inner loop of constant length the outer count is made without a sign, so the refusal of a count without a sign behind a signed guard holds only for one element per pass (probe runs/low/claude/leafold/sb.cpp sb2: 9 rows, now 1, exact after the search). (n) **Callee reads behind a call** (`rc/rcsig.cs` live_in): the registers a later callee reads count as parameters only in front of the first call, and code of another function reached by a jump behind a call counts as a callee's: the scan of a later callee is not exact enough, and with the narrowed kill sets a function of 1,107 bytes got two made-up parameters (c891, 19 -> 42 rows; back to 19 on c896). (o) **Unrolled sums over two joined arrays** (`rc/rcloop.reduce.cs` sumsjoined, option red): LurUnrollReduction 1016ff90 (ch11b 11.281, 11.340) with the arrays joined by LoptCombineInductionVariables 1015f1c0 (11.153 step 2): behind `n - k >= 2` the count c = (n - k - 2) / 2 + 1 and the rest's index r = 2c; the body adds E(2j) to one sum and E(2j + 1) to a second, every access going through the stepped pointer p (over the array it started on) or the difference d + p (the other array), the step of p where the scheduler put it (the accesses behind it carry its correction, SchmdBreakDep 100e5fa0); the one pass adds E(r) to a third sum. Back to one loop over the rest's own element E(r) with r as a signed index from 0, without a second guard when the compiler's copied first test already encloses the block (LgZtripTest1 100496c0). Probes runs/low/claude/leafold/vr3.cpp: vt1 (a 64-bit dot product, 157 B, 38 rows before), vt4 (169 B, 2 before) exact in the first text; in vectorized functions the rest loop is turned back while the packed loop in front stays (vr2.cpp vs3 65 -> 83 rows, vr3.cpp vt2 66 -> 81: the packed part is row 09's).

**102.13 Review 14 (1 January 2027, evening; runs/low/review14/report.md).** (a) **Fills of floats** (`rc/rcloop.fill.cs`): the float put into the bytes of a whole number is read once: a parameter, variable or constant stands for itself; a computation without loads and calls that the compiler put between the guard and the fill goes into a variable of its own in front of the loop; anything else (a call, a load, a line outside the guard) keeps the whole number with the float's bits as the element, as before (probe runs/low/review14/fp.cpp: `getf()` had been called in every pass, p1 to p6 now as good as c868 or better, p5 64 B 2 rows against 1). (b) **Vector sets** (`rc/rcvecset.cs`): a parameter handed to `_mm_set1_ps` and its kin counts as a use as a scalar; a set whose element would stay a vector parameter is not written (vs.cpp v1, 46 B: a compile failure, now exact; v9 as c868). (c) **Tail jumps** (`rc/rcdec.cs` slot): the stack arguments of a tail jump are taken only inside the caller's own parameter area; beyond it the callee does not read them (LoCheckCallRetToJmp 1016cfe0 makes no jump when the area is larger than the caller's own parameter slots, unless MscParamIsDead 1016d9d0 says the callee does not read the slot): a function of 38 bytes had got 8 made-up arguments (c897). The width of a stack argument that is stored (tf4, 13 B: a qword where the compiler wrote a dword) is noted. (d) **Probe images**: data stubs of 1 MB.

**102.14 Sums of a known count (1 January 2027, evening; `rc/rcloop.fixed.cs`, option red).** LurDetermineReductionUnrollAmount 101a0240 (ch11b 11.222) gives a sum loop whose known count is above the complete limit the first of 4, 3, 2 copies that divides the count; LurUnrollDoFixedAmount 10173b60 (11.274) writes them into one body, and LurRenameReductions 101ac130 with LurFinalReductionCode 101b1120 (11.281, fixed form) gives every copy but the first a sum of its own, started at 0 and added to the first one behind the loop. (a) **Counted up** (sumsfixed): the counter steps by K up to the constant; copy j reads the counter plus j and the stepped pointer j elements further on. Back to one loop; a stepped parameter that nothing reads behind the loop was the base of `a[i]` (LoptStrengthReduce 1015e900), so the access goes back to the index; the loop is written with its test at the top, because LurClassifyLoop 10088700 (11.210 rule 4) never unrolls a loop without the copied first test (a `do` loop), and with constant ends that test left no trace. (b) **Counted down** (sumsfixeddown): LoptCountedLoop 10157900 replaced the counter by a count c = N / K going down to 0, and every value of the counter is a variable of its own that steps by K times its step (a pointer, `k + i`); copy j reads each of them j steps further on. Back to `i = 0; while (i < N) { s += e(i); i++; }` with every stepped value as its start plus i times its step. Probes runs/low/claude/leafold/ur2.cpp u14 (55 B, 17 rows before) and ur3.cpp w12 (4 copies, 106 B, 34 before), w15 (3 copies, 84 B, 53), w14 (2 copies with `k + i`, 55 B, 54): exact in the first text; vectorized sums of a known count (u12, u9) stay (row 09). The 400 big look functions and the 1,500 small ones: no text changed. (c) **After review 15** (runs/low/review15/report.md): inside an enclosing loop the counter (and, counted down, every stepped value and the count) must start anew in it, and a pointer that goes on over the outer passes keeps its step instead of becoming `a[i]` (the inner loop had read the same first row in every outer pass: fy.cpp y5, 101 B, is now exact with the right meaning, 32 rows on c899); a start that calls or loads stays in front of the loop and the variable, no longer stepped, holds it (fm.cpp m2 had called gp() in every pass; fd.cpp d3, d4, wrong already on c899 through the later loop rewrite, are now right and exact); a stepped value read bare in a copy is refused (fw.cpp w2); reads behind a step at offset 0 are corrected too, and a stepped value or the count read in front of the loop is refused. On the review's 145 probe functions against c899: 32 nearer (25 of them now exact), 5 further with the right meaning (h8, h10, h11 3 -> 9 rows, n3, and h3 by one row).

**102.15 Sums of a count no copy number divides (1 January 2027, evening; `rc/rcloop.fixed.cs` sumsmodconst).** A known count that none of 4, 3, 2 divides gets 2 copies (LurDetermineReductionUnrollAmount 101a0240, 11.222 rule 6) in the modulo form of LurUnrollModuloDoLoop (11.273): the loop up to n - 1 and one pass more when i < n, with a sum of its own for the second copy and for the pass; with constant ends the guard and the limit are decided and folded, so no guard is left. Back to one loop that adds the pass's element (in parentheses) to the first sum; the meet keeps its casts, the other sums written there as 0. Refused: a sum read in the elements or anywhere but its start, its copy and the meet; a loop inside another loop (there the form came from sources that wrote the two sums themselves: review 16, runs/low/review16/ m4, m5, m9). Probe runs/low/claude/leafold/ur4.cpp m13 (71 B): 8 -> 0 rows; review 16's probes of this rule all at their c902 values or better (P6, P8, P10 wrong or not compiling with the first version, now exact). The 400 big look functions and the 1,500 small ones: no text changed (c907).

**102.17 Vectorized sums of a known count (2 January 2027; `rc/rcloop.fixed.cs` sumsmodconst carried, packedprefix).** LOOP_StripMine 101a6a10 (09B.35, read) splits a vectorized loop into the packed loop for the first elements and a copy for the rest; with a known count the packed loop is unrolled completely (two 16-byte loads added, the lanes added together) and the rest is in the modulo form with constant ends, its third sum starting from the packed result. Back in two steps, taken only together: the rest becomes one loop adding to that sum from where the packed part stopped, and a packed part of plain 4-byte loads of one array at 0, 16, .. that feeds it becomes a start of 0 with the loop from 0. Refused: a store or a call between the packed loads and the loop, a counter that starts at n - 1 or behind. Which routine adds the lanes together: not verified in the code. Probe runs/low/claude/leafold/ur2.cpp u12 (115 B): 26 -> 2 rows (one instruction's order left). Review 18 (runs/low/review18/report.md) found five compile failures (the counter's start replaced over the whole line) and losses where the rest alone was rewritten; fixed: on its 261 probe functions 69 nearer, 1 further (402 B, 110 -> 111), none failing. The 400 big look functions and the 1,500 small ones: no text changed.

**102.18 The processor check in front of a packed loop (2 January 2027; `rc/rcfn.cs` unroll, isa).** VECT_IsaRuntimeChecks 101b1280 (read) puts a compare of the library's processor level global with the level the packed code needs (2 for SSE4.1, `pmulld`) in front of the packed loop and a `jl` to the scalar loop; the scheduler may put moves between the compare and the jump. The region behind that guard is taken back like the one behind a count guard, but only for this compare (the library's variable `__isa_available` against 2, walked back over moves, `lea`, extensions, vector moves and `xorps`; its address from the debug file, `rc/rcpe.cs` isalevel: the program's public symbols, for the game its data symbols; without a debug file no processor check is recognised) and only when the region holds packed instructions. A source's own `if (g >= 2)` has the same bytes but for the address (review 19: 12 probe functions lost their guarded loop with a compare of any global); in the game a static-initializer fence is compared with 2 28,421 times, `__isa_available` once. The two earlier forms (any compare walked back, review 16) were withdrawn. Every region taken back now also needs its rest loop to go on from the region (`goeson`: an operand of the rest loop's test comes, through copies, extensions and sums in front of it, from a register the region writes; LurUnroll 100866b0: the main loop falls into the rest loop, which takes its counter over): review 19 found the 2-copy rest of a known count taken for a main region with the source's next loop as its rest (6 functions, wrong meaning since before). Other levels than 2: not verified in the code. Probe runs/low/claude/leafold/ur2.cpp u9 (193 B, a sum of 27 elements): 85 -> 50 rows; review 16's guard probes (h1.cpp, h2.cpp, g1.cpp) unchanged, h3 (296 B) keeps its guarded loop; review16/v3.cpp x4 (283 B, a dot product of 40): 57 -> 69 rows with the right meaning (the rest loop with a stepped pointer, not taken by the sum rules).

**102.19 A product split across a sum (2 January 2027; `rc/rclow.cs` products).** Mul2Shift 1004dc70 writes `x*3` as `x + x*2`; BuildAddr 10062950 (12.7, the exchange) then moves the other term of `s + (x + x*2)` into the definition, so the code reads `lea t, [x + s]; lea d, [t + x*2]`. Back: in an integer sum `(p + q) + x*k` with p (or q) the same x, the two parts are one product again and the other term stays: `x*3 + s`. Probes ur2.cpp u9, review16/h1.cpp h3.

**102.20 The modulo form behind a packed part that was taken back (2 January 2027; `rc/rcloop.fixed.cs` normmod).** When rcfn.cs unroll takes back a packed part, the rest loop's counter starts at a constant, and the text shows compares of two constants (`if (0 < 27)`), dead code behind a `return`, the sum written last (`s = e + s`) and a copy of the counter read only by the rest test. sumsmodconst is tried once more on a copy with these forms normalised: compares of two constants decided (the compiler folds them at set-up: FgSimpleFoldCmps 100b31b0, 03.12), code behind a `return` of the same block dropped, `s = e + s` of an integer sum written `s = s + e` (OptLeftWeightTree 100abf60 sorts both the same, 07.94), the copy replaced by the counter; the copy is kept only when the rule then takes the loop. Probe ur2.cpp u9: 50 -> 2 rows (the counter's width left: the compiler extends a 4-byte `int i` at the start of the rest, our counter is 8 bytes).

**102.21 The source's own sum where the copies meet (2 January 2027; `rc/rcloop.reduce.cs` sums, `rc/rcloop.fixed.cs` sumsmodconst).** LurRenameReductions 101ac130 gives the copies of an unrolled sum sums of their own and keeps the source's sum for the rest pass; LurFinalReductionCode 101b1120 adds the copies' sums into it behind the loop: `s = s + (w + v)`, and s is read behind that as the result. The rules took only a meet that is a return or an assignment to another variable. Now also this one: the source's sum is the one that stays (it holds the value on every way, also where the loop is not reached), the copies' sums go. The comparison of the two copies' elements drops the parentheses a load written out through a temporary stands in (`(*(s4*)(..)) * 3`). And the sum rules are tried once more on a copy normalised as in 102.20 (kept only when a rule then takes a loop). Probes review16/h1.cpp h3 (296 B, the unknown count behind a vectorized loop): 75 -> 2 rows; review19/p3.cpp t4 (274 B, a known count of 27): 61 -> 5.

**102.22 A counted loop whose guard reads the 8-byte count (2 January 2027; `rc/rcloop.b.cs` back, frontread).** LoptCountedLoop 10157900 makes an 8-byte count of its own, and LurHoistConverts 10049d40 can put its extension in front of the guard, which then tests the count itself: `n = (s8)limit; if (n > 0) { do .. n = n - 1; while (n != 0); }`; code in front of the loop may read the count as well. The loop rewrite wrote the source's 4-byte index back, set it inside the guard and replaced the count everywhere by the index's extension, so the guard (and a call argument in front of the loop) read the index before it was set: a wrong meaning since before tonight. Now the new index starts where the count started, in front of every read. Probes review19/p1.cpp p7 (113 B, right meaning, 40 rows; c912 had deleted the loop), the game: 0x1418e5180 (240 B) 46 -> 27 rows, among the 400 big look functions 1,488 B 97 -> 88 and 1,792 B 8 -> 7, none further.

**102.23 An element read at each place (2 January 2027; row 08; `rc/rclow.cs` products, `rc/rcalt.reread.cs` likeread).** FactVar 100aec40 (Factoring 100ae870, proved in `model/Expr.cs`) joins multiples of one leaf, `x*a + x*b` into `x*(a + b)`, but not of a memory read; SsaAliasedRewrite 10158960 (08) joins the reads of an element with a variable index into one value only behind the expression optimizer; Mul2Shift 1004dc70 (12.1) takes apart only +-1, 3, 5, 9 times a power of two and never writes an addition or subtraction of a shifted value. So a sum of two multiples of one value in the bytes that is not one `lea` (x + x*2, x*4, x*8) or a doubling was two leaves when the expression optimizer ran: the source read the element again. The lifter folded such sums (`lea t, [x + x*2]; add t, x` into `x * 4`) and lost that; now it keeps them apart (option RC_LK=0: folded), and a variable set to an element load that stands in such a sum is written as the load at its later mentions in that line, when no line between writes memory (option lkr). Probe runs/low/claude/leafold/ss.cpp e1 (24 B): 9 -> 3 rows (left: the source's `s -= a[i]; return s + a[i];` are two statements, one tree cancels `- x + x`: statement boundaries, layer 07). The 400 big look functions and the 1,500 small ones: no text changed.

**102.24 Review 20's fixes (2 January 2027).** Count guards only in the relation LurCreatePeelGuard writes (11.273 step 6: `if (count < k) goto R`): `jl`, `jb`, `jle`, `jbe`; a zero-trip test `i >= n` to behind the loop (`jge`) is none (13 probes of review 20 lost a sum of a known count followed by another loop). `goeson` refuses a call in front of the rest loop and a latch whose test it cannot read (it read no `comiss` before). normmod: `} else {` is a close and an open (the fold of a compare of two constants keeps the first branch or the else, the scan behind a `return` counts it right), `s = e + s` only without an operator weaker than `+` in e (`k << x + s` is `k << (x + s)`) and written `s = s + (e)`. The own-sum rules allow the source's sum to be changed behind the meet (review20/o.cpp k12, 265 B: 74 -> 58 rows). Review 20's 163 probe functions against c912: 84 nearer, 6 further with the right meaning, 1 compile error that c912 had as well (e12).

**102.25 The stack cookie in programs with a debug file, and readown's command line (2 January 2027; `rc/rcpe.cs` guard, `scripts/readown.cs`, `rc/extbuild.cs`).** `rcpe.guard` found the cookie through the load configuration and its test through its code, which a program without the library's start-up code lacks (the probes of readown): now also by the debug file's names `__security_cookie`, `__security_check_cookie`. readown compiled every text with rcext's default command line (`/GS-`), not with the reader's own choice (`rcbench.flag_sets_of`: the program's line, `/GS` where the function tests the cookie): now with that choice, and `RCEXT_FLAGS` sets the probe file's line as well. GSOpt 1005f3f0 / GSOptAnalyzeFunc 10099dc0 (03.95, 03.96, read) keep the cookie only for a buffer candidate with a use they cannot bound; which locals are candidates the front end decides (c1xx, not decompiled): on probes a `char[64]`, an `int[10]` and the reader's own struct of a local (over 8 bytes, no pointers) are, so the reader's texts need no rule of their own. Probe runs/low/claude/leafold/gs1.cpp (with `RCEXT_FLAGS="/O2 /Gy /GS /MD /EHsc /GR"`): 4 of 5 exact (constant indexes only: no cookie, exact as well); b4 (55 B, an `int[10]` handed on) keeps 2 rows: the printer takes the symbol's type size (32) where the lifter's object reaches the cookie (40). A rule that kept the object under the cookie up to it (QSortColors 101884a0 by StkGSBufferLevel 101a70d0, 18.7; the cookie gets the next place, 18.5) was withdrawn: it moved a game function's object layout (0x1422d97b0, 343 B) and did not reach the printer.

**102.26 setjmp by name (2 January 2027; `rc/rcpe.cs` setjmps, `rc/rclow.b.cs` i_call, `rc/rcil2c.cs`).** `_setjmp` is an intrinsic of the front end (number 0xdb, `_setjmpex` 0x11e; 05.4.9): the code generator gives it the frame as a second argument (`mov rdx, rsp`), and GetFuncSetjmpInterf 101a59b0 keeps every local wanted behind it in memory. A call to a function the debug file (or an import slot) names `_setjmp` is written as the intrinsic with its one argument (`_setjmp((_JBTYPE*)p)`, `#include <setjmp.h>`), so the compiler makes those choices itself. The frame argument is still read as the address of a frame object (an object over the frame keeps the locals in memory); dropping it (`rc/rcfn.cs` _setjmpframe, RC_SJMP=1) lets the lifter split such a local and drop its stores behind the setjmp, a wrong meaning: off. Probe runs/low/claude/leafold/sj.cpp sj3 (70 B): 12 -> 7 rows. Review 22 fixed: the intrinsic counts as having an effect (it was dropped when its result went unused, or written at its one use behind calls in between: a longjmp from those calls went to an unset buffer); it destroys the scratch registers as a call does (the next call no longer gets the old rdx); `_setjmpex` keeps its own name; the linker's thunks `jmp [slot]` through the import are known (the game's nine setjmp calls, among them 0x141a5c820, 152 B); the buffer is read from rcx when the call has no argument record. Review 22's 42 setjmp probe functions against c912: 36 nearer, 1 further with the right meaning (u5: a `volatile` local is kept in memory but loses its `volatile`). Left: a local wanted behind setjmp as one variable kept in memory without the object over the frame.

**102.27 Review 21's fixes (2 January 2027).** likeread takes only a whole load (`a[i] & 1023` is no load), writes it in parentheses, and not when a variable the load's address reads (a parameter too) is set between the load and the use (the index stepped between gave a[i + 3] for a[i + 1]); normmod's counter copy is not replaced when the counter changes up to the copy's last reader; readown makes the probe image anew when RCEXT_FLAGS changed. Review 21's probe files (133 functions) against c912: 31 nearer, 3 further with the right meaning.

**102.28 Volatile locals (2 January 2027; `rc/rclow.cs` the frame scan, `rc/rclow.surv.cs` volframe; row 12).** A frame cell is a volatile local when (a) it is loaded again while the register that stored or loaded it still holds the value, with no call and no store to memory between: store forwarding would have taken the known value (GoptOptimizeInstr 1005a7a0, 10.50.1), a volatile access keeps its own load (Volatilize 10099400, MscConvertVolatileOps 100974a0: 12.4, 12.8); or (b) it is updated in place in a function where no frame address is taken at all: Opeq 1004dde0 (12.2) writes an update in place only for a variable in memory, and a local whose address is not taken is a register candidate (GrgIdentifyCandidates, 12.10 step 9). Such a cell is kept in memory and its loads and stores are volatile (the printer declares it `volatile`). (b) is off (RC_VLORMW=1): members of escaping objects and the allocator's spill slots are updated in place as well (15 further of 27 changed big functions; the register-pressure probes leafold/h2.cpp gp 4 -> 47, r1.cpp spill1 41 -> 57 rows); so vq.cpp q1 and q3 (an update in place of a volatile local) stay open (7, 19 rows). Exact by (a): vq.cpp q2, leafold/vo.cpp v5, review22/sjc.cpp u5, sjb.cpp t4. Review 23: (a) not in functions that call setjmp (a wrong meaning there, vj.cpp j4), and the product fold leaves two reads of a volatile cell apart (`x + x`: review23/vv.cpp v1, v2, v6, w1 to w6 exact); counting a reload into the same register and movsx/movzx/movss/movsd as well gave 11 further of 22 changed big functions: withdrawn (volatile char, short, float stay open). On the 400 big look functions 5 nearer (936 B 102 -> 33, three of 904 B 100 -> 30, 1,233 B 152 -> 148), 1 further (1,362 B 224 -> 236: a member of an escaping object loaded twice in a row, which may be the allocator loading a value from its home again, row 16); the 1,500 small ones 1 nearer (449 B 25 -> 3).

**102.16 The late passes undone by a choice in memory (`model/BackLate.cs`, integrated 1 January 2027; a pass inverse in the model's memory, not used by the reader).** The tail chain behind the frame undoes LoFinalRunAtEnd, Schedule, MscClean, MdmOptimizeProlog and LateGlobalOptimize with the old inverses; where replaying the forward passes does not give the observed list back, a few other inputs of LateGlobalOptimize are tried (a prologue form, a test in front of a lea, a short load, a comparison with zero, a scaled index), each kept only when its replay gives the list back. The early flow mode (T+0xdd28), which dop2_CodegenFinish 10091c90 clears on exit, is restored always (it is 1 at the entry of the tail in all 467 known functions). `BackChain.undoTail` goes through it. On the 467 known functions (t42c..t42f): `TailBehindFrameBack` 391 -> 408, `FrameToBytesBack` 287 -> 293, `CodegenToBytesBack` 222 -> 229, `RegToBytesBack` 270 -> 277, `FullBackToC` 440 = 440. Review 17 (runs/low/review17/report.md): the tail count measures the search itself (an input is kept when its replay matches, the prover's own check), no inverse gives back the real input (0 of 467), and the candidates that pinned values with barrier marks gave inputs no compile produces and reached the printed C++: they were taken out. Whether each candidate matches the routine it names: not verified in the code.

**102.2a Callees of the same file put in front (first build, option `RC_KNOWN=1`, off by default; `rc/rctu.cs`, `rc rctu ADDR OUT`).** With a program table that knows the object files (`RC_PROG`, built with the debug file), every direct callee in the caller's object file whose first text is in the library (`RC_LIBRARY`) goes in front of the caller: its text in a namespace of its own (C++ linkage, its own types), its function `__forceinline` there, and a definition of the callee's name with the caller's declared types that calls it, `__declspec(noinline)` because the bytes show a call; callees whose arguments or result change class are left extern. Applied to every text the reader compiles (`rcbatch.run`). Measured on the first texts of the 205 big look functions that have such a callee in the library: 9 exact with and without, no text nearer, one further, and on the 22 known big functions whose sources define a same-file callee: no text changed. Why, read in the composed texts: the callee's own callees stay extern, so its summary still says "touches everything" (ItfBuildCallInterf 100d0d40 takes the callee's summary as it is). What is missing: the closure of the same-file callees (callees of callees), and one signature per function for all texts (the callee's own, from its first text), which is layer 02 of the program pass. The sign in the bytes stays rare (102.2: at most 18 of 394 big functions). **Asked of the compiler (31 December, evening):** on the 155 known big functions whose printed first list equals the true one and whose code differs, 92 symbols in 30 functions have their address escaping in our compile only (+0x9 bit 2, ProcessOprGoingGlobal 100d0ba0); with every callee unknown on both sides (`RC_CLPATCH=10197eb0=31C0C3`, the true sources compiled anew with `RC_TRUTHFRESH=1`) none is left, and in 20 of the 30 the source's own code changes once its callees are unknown (`rc symdiff` sd_5 / sd_4, `levels` la_esc1). So the knowledge of same-file callees is a real gap of the way back for big functions; what is to be built is the closure and the common signatures named above. **Second build (closure, `rc/rctu.cs`):** the same-file callees of callees up to 3 levels and 40 functions, each in its namespace, and a definition calling the member's own body for every declaration of a member in every text (so no common signature is needed); further folders of first texts `RC_KNOWNLIB` (`rc reach`), and `RC_KNOWNEXACT` to take only members whose first text is exact. On the 30 functions: escape differences 92 -> 55 with the library alone, -> 13 with the 473 missing texts written, -> 81 with exact texts only. Layer A on the 155 equal-list misses (12 exact without): 11, 5 and 10 exact. So the knowledge reaches the compiler, but texts that are not exact give it summaries the original callees did not have, and even exact ones cost two functions; the option stays off.

**102.3 A struct parameter the inlined body never reads** (`rc/rcil2c.cs` helper builder, option `RCPR_atpar=1`, off by default). ActualsToFormals 10060930 (ch04 04.24, proved): a parameter the inlined body does not read is put in and its copy goes; one that is read becomes a nameless local set by `parameter <- value` (0x525 for a struct). When the true first list has that copy and our printed helper body never names the parameter, the source's body read it. Probe `runs/low/claude/mprobe/m4.cpp`: `at(v)` (an empty inline function taking a reference) and a method call on the object give the copy; an empty body, `(void)v` and a by-value helper do not. Written as `at(v);` at the start of the helper's body: the first lists of the functions with such copies agree (0x141ee0110, 1,887 bytes), but layer A on 630 big functions goes 285 to 284 (one gained, two lost: the extra inlined helper changes other state). Kept as an option.

**102.4 Inner scopes nest** (`rc/rcil2c.cs` `scoped`, option `RCPR_nest`). ItfRepairScopes 10099610 / ItfRepairOneScope 1017a100 (ch05 05.3.1-2, read) list each local in the scope it is used in; the scopes of the front end nest. ItfRemoveScopes 100cc6d0 (05.3.5) gives every named, address-taken local over 16 bytes in the list of an inner scope a 0x577 "dead from here" behind the scope's start (StkIsScopeSensitiveLocal 100cc8f0); the stack packer and the dead-store pass use it. The printer opened a block per captured scope over the lines that use its variables and dropped any scope whose span crossed a wider one, so its objects went to the top and lost the mark (52 of 54 marks of 17 layer-A misses belonged to a captured inner scope, `rc scopecheck`). Now each scope's span is widened to hold its inner scopes' spans first, as the front end's nesting demands. Layer A on 630 big known functions: 285 to 287 (3 gained, 1 lost).

**Corrections after review 6 (31 December 2026).** Level 2 (`rcplace.regs.cs`) never takes a text it took before (in plain mode a made-up verdict let a step and its inverse be taken by turns until the time was out), and `rcplace.solve` keeps level 2's text only when it is not worse than its input. Step "same" (101.29): the backward scan stops at a label, a jump and a read through a pointer. (That every call counts as a write changed nothing: every call the reader writes by name was already in the list of effects; a call such as `strcpy` with an address argument the reader does not write by name. Review 7.) Step "close" (101.30) is not offered for an object whose address is kept in a variable or in memory; in the census of 101.30, 79 steps brought the list nearer to the source's and 111 further. Rule 102.1 applies to every list the compiler made (not only to lists that already carry a mark) and only to locals; globals and parameters were not probed.

**102.6 One variable or two for a two-operand definition** (`model/HiddenSolve.cs` ColorWhy.split, `rc/rchidden.cs` written, option `RC_SPLIT=1`, off by default; `rc splitprobe FILE.cpp ONE TWO [other]`). From `w = x op y` chapter 13 makes the two-operand form `T <- x; T = op T, y; w <- T` (ch13 rule 3, LoMdGetOpeqPairs; an exchangeable opcode, property bit 0x1000 of 10009fd8, copies the source the optimizer put first); from `x = x op y` nothing. NColor 10066390 step 3 makes the three operands of T one chain by their tie +0x28 (ch16 16.2) and NColSubsumption 1009ab40 joins the copies when neither side is written while the other lives (16.16): the joined lifetime keeps the index of w (16.16 step 4) and the copies keep their numbers as 0x577, which can change the order of 16.30 and so the registers; in the bytes no copy is left. Probe `runs/low/claude/leafold/s2.cpp` (compiler): one variable and two give the same code for sub in this probe, other code for xor and imul (there the copied source lives on and the copy stays). The model step splits a two-operand instruction in front of NColor: the temporary T tied by +0x28 with its definition link on the first copy, a new local w (class 4, the front-end record of x) with its own register candidate (GrgNewGlobreg 10188eb0, `Grg.register`), and the readers that only this definition reaches (over the blocks, a two-operand definition carries the value on, any other ends a way; refused when another definition or the entry reaches one of them too) read w. Proved with `rc splitprobe`: the finished lists of the model for ones, onex, onem split equal the compiler's for twos, twox, twom (xor and imul with the other source copied). The text: `t = x op y; x = t;` with the readers behind reading t (rcvars.split) compiles to the code of the two-variable source (probe s3.cpp, sub and xor). Not modelled: add, which the compiler turns into a lea from `w = x + y` (probe s1.cpp; AddrModes 10062620, 12.6); a constant as second source (not verified in the code). **The way back, `join`** (ColorWhy.join): the chain `T <- x; T = op T, y; w <- T` (T a temporary tied by +0x28, x and w variables with register candidates; for an exchangeable opcode also `T <- y; T = op T, x`) where x is read by nobody behind it becomes `x = op x, y`: the two copies go and every operand of w's register candidate becomes x's; refused when another definition of x (or the entry) reaches one of w's readers. Proved with `rc splitprobe FILE twos ones join`: for sub, xor and imul the model's lists in front of NColor and behind it equal the compiler's for the one-variable source. Text: rcalt.own (w is v).

**102.7 Rules of 1 January 2027, layers 16 to 11** (each proved on probes in `runs/low/claude/leafold/`, checked once on the 400 big look functions, then attacked by review 8, `runs/low/review8/report.md`, whose findings are fixed):
- **Order of values, cut values** (`rc/rclow.e.cs` ranked, option rkcut): NColPrioritizeCandidates 10184d70 / 16.128: the value that should have come first is no witness when it is stored to and loaded from a frame home (NColMinimizeRangeLiveness 100c7f00, NColExtraLoad 100c9bc0). Probe r1.cpp.
- **Parts of vector variables** (`rc/rcalt.lane.cs` parts): ExtractSubreg 100cc9a0 (15.34), member reads in another order than intrinsics (option vpart, axis `is`); `_mm_set1_epi32` for the in-place shuffle of CgiMMReplicateArg 101af860 (13.82, default). Probes x1.cpp, x3.cpp.
- **Add with carry** (`rc/rclow.cs` carried): MscAddWithCarry 101a2330 (13.9): `adc d, s` behind a compare is d + s + the unsigned `<`; the lifter had read it as a `cmovb`. Probe k1.cpp.
- **Lock xor with its zero flag** (`rc/rclow.b.cs` locked): MscLockXorPeep 101a9410 (13.11): `_InterlockedXor(p, v) == v`, one flag reader only. Probe k1.cpp.
- **Merged returns** (`rc/rcalt.retmerge.cs`): FgReturnValueMerge 1019d8f0 (13.2), for functions made for size (option rvm), the arm's value without calls, and without memory reads when the return calls. Probes rv1.cpp, rv2.cpp.
- **A global read again** (`rc/rclow.surv.cs` loadedtwice, option vld): MscConvertVolatileOps 100974a0 / Volatilize 10099400 (12.4, 12.8); fences end the stretch. Probe vo.cpp.
- **Products of the counter** (`rc/rcloop.product.cs` products, options prod / axis `any`): LoptStrengthReduce 1015e900 (11.153), the start at the end of the pad; **loops tested at the top** (rotated, option rot): LoptCalcLoopCount 1015d1e0 (11.154 D) counts only those; **a start read behind its guard** (inits): moved in front of the guard, where the machine code sets it. Probes iv.cpp, iv2.cpp, iv3.cpp, ur.cpp.
- **Split three-part lea** (`rc/rclow.cs` products): Mul2Shift 1004dc70 with PpSsaSplitComplexLea 100e7920 / LoFinalLower 100b00b0: `(x*2 + c) + x` is `x*3 + c`. Probe ur.cpp u5.
- **Tool**: `rc/rcpe.cs` reads an image without an exception directory (leaf functions only).
Not built and seen wrong on probes (at commit 577ec5c): the rest of an unrolled sum, the loop rewrite `rcloop.natural` (two wrong meanings), the fold `(x + x*2) + x` into `x*4` (ss.cpp e1), a float result beside a loop counter in rax (ur.cpp u4 comes back as `void`). The first two are built in 102.8.

**102.8 Loops, after review 9.** (a) **The loop rewrite keeps the guard** (`rc/rcloop.b.cs` back): a variable set in front of the loop inside the guard, or the index, that is read anywhere outside the guard (behind it, in front of it inside an enclosing loop) would lose its value on the way that skips the loop; the rewrite refuses then (probes runs/low/review8/lq.cpp, runs/low/review9/gd.cpp g1, g2). (b) **The index's step moves to the end** when its 8-byte twin is read behind it: the scheduler moved the step up and corrected the twin's access by its displacement (SchmdBreakDep 100e5fa0; probe ul.cpp k1). (c) **The rest of an unrolled sum** (`rc/rcloop.reduce.cs` sums, option red, in front of the loop rewrite): LurUnrollReduction 1016ff90 (ch11b 11.281, 11.321 points 4, 6, 11.340) makes of `s += e(i)` a loop behind `n >= 2` with a second sum for the next element, steps of 2 up to n - 1, one pass for `i < n` into a third sum, and the three added; here it goes back to one loop with one sum behind `0 < n` (none when the vectorized loop's test already stands around it). Conditions (review 9): whole numbers of one width, the second and third sum and the index set to 0 once in front of the test, the index read only in front of its step, nothing but the place where the three meet reads them behind the loop, the index not at all. Probes ur.cpp u1, u3, iv.cpp i1 exact (59, 17, 59 rows before); review 9's hand-written loops of the same shape (runs/low/review9/hw2.cpp, hw3.cpp) are refused or right: 12 of 14 exact as without the rule. Not checked: the order of the last additions (11.340).

**102.9 Loops and results, 2 January 2027.** (a) **Unrolled sums counted down** (`rc/rcloop.reduce.cs` sumsdown): the main loop of LurUnrollReduction 1016ff90 over a stepped pointer (LoptStrengthReduce 1015e900) and counted down to 0 (LoptCountedLoop 10157900, 11.154 C): `p = base + k * size`, `c = (n - 2) / 2 + 1`, the rest's index `r = c + c`, the rest reading base[k + r] (its address compared whole: the same base, size and element type, the index the main loop's k plus r term by term); back to one loop over the rest's element with r from 0. Probe runs/low/claude/leafold/sw.cpp r1 exact (18 rows before). (b) **An element that is a value of the index** (`s += a[i] + k`, the next copy adds one more: the index is one term of the element's sum, under widening casts at most, and no other term reads it; every narrowing cast is kept) with a value moved in front of the loop (GoptInvariantCodeMotion 1015c7c0; only one set once, that calls nothing and reads nothing the loop writes, and that nothing outside the loop reads): probe ss.cpp e2 exact (22 rows before). (c) **A float result beside a loop counter** (`rc/rcdec.cs` `_xmm0_selfonly`): without a debug record, when rax only held a value the code read itself, xmm0 is unread behind its last write before every `ret`, and in the whole function xmm0 is read by nothing but its own next value (no store, compare, copy into another register, no call in the function), the result is a float: GdfModifyLoopBottomLiveOut 1009cd10 (ch07 07.76) takes out a user variable that a loop only uses for its own next value unless it is live behind the loop (two variables that feed each other stay, so only xmm0 itself counts); probe runs/low/claude/leafold/dp.cpp d1, d2: such a sum leaves no instruction, d3 returns it. A value stored from xmm0 (review 8, w7) or compared in a loop (review 10, vf4.cpp x9) says nothing. (d) **The loop tested at the top** (rotated) compares the test with copies made once in front written out (neither side written between copy and test) and casts kept, except those that give a variable its own type again. Probe ur.cpp u4 (a float sum unrolled four times into one sum) exact with (c) and (d), 25 rows before. (e) **Review 10** (runs/low/review10/report.md) found the element of (a) compared by names only, calls moved into the loop by (b), narrowing casts lost in (b) and (d), a copy's source written before the test in (d), reads of the sums in front of the test, and (c) deciding float for a loop that compares xmm0; all fixed, its probes dw3 g2/g3, hs2 c2/c5, hs3 c7, vf4 x9, rt q2-q5, rt2 p1/p3/p5, rt3/rt4 p6-p10 now as with the rules off or exact. Outside these rules it found the loop rewrite (`rc/rcloop.b.cs` guards) taking a guard for the loop's first test when the two differ by a cast that changes a variable's value (a narrower cast, the other sign, or a signed value widened without sign): such casts, copies written out, must now be the same on both sides (`castsdiffer`).

**102.10 Reviews 10 and 11, division by 2^k, sums written out, 1 January 2027.** (a) **Review 10 and 11 fixes** (runs/low/review10/report.md, runs/low/review11/report.md): sumsdown compares the rest's element as a whole; both sum rules compare with `kw` (a lone variable under 8-byte casts is E(v), an 8-byte cast of a group of 8-byte terms only reinterprets, so a 4-byte sum made wide stays apart from an 8-byte sum); a value moved in front of the loop calls nothing and reads nothing the loop writes; `unjoined` refuses an access behind the counter's step, a difference read in front of the loop, a start written from the pointer's start on, a label or block between; `emptied` stops at labels and refuses a step variable set in between; the loop rewrite's guard (`rc/rcloop.b.cs` guards, `castsdiffer`) and the rotated test (`rotated` canon) refuse a cast to 1, 2 or 4 bytes that changes a value on one side only (on a variable, an expression, a definition written out, a cast chain; `(s4)(s8..)v` of a 4-byte v of the same type is v); the options red, empt, unj, pw2 are search alternatives. (b) **A float result** (`rc/rcdec.cs` `_xmm0_selfonly`, `_reducible`): only when the function has an accumulation into xmm0, no call, every read of xmm0 writes xmm0, and every loop has one entry (dominators and a depth-first walk): GdfModifyLoopBottomLiveOut 1009cd10 (ch07 07.76) takes out a user variable that a regular loop only uses for its own next value unless it is live behind the loop (probes runs/low/claude/leafold/dp.cpp d1 to d3; review 11 xg.cpp g1, g2: a loop with a goto into it keeps the dead float). (c) **Division and remainder by 2^k** (`rc/rcpow2.cs`, option pw2, behind the loop rules): LoDivOrRemByPow2 1014d5f0 writes `x / 2^k` as `(x + (sign(x) & m)) >> k` and `x % 2^k` as `((x + s) & m) - s` or, for up to 4 bytes, with a jump (`v = x & (INT_MIN | m); if (v < 0) v = ((v - 1) | -2^k) + 1`); a late pass may share the sign and the sum. Back to `/` and `%` where the text is a whole operand; temporaries only when x keeps its value up to their last reader. Probes dv.cpp dv1 to dv5 exact (dv3 5, dv4 11, dv5 3 rows before). (d) **Sums with several additions per copy** (`rcloop.reduce.cs` sums): temporaries written out, the second copy the first with i + 1 (`bysub`, LurUnrollReduction 1016ff90 copies the body with the index one further), temporaries in the rest pass: probe ul2.cpp k3 (231 B) exact, 56 rows before. (e) **Probe images with thread-local data** (`rc/extbuild.cs` `tls_obj`): linked without the CRT they had no thread-local directory, so `_tls_index` could not be told from other loads; a small tlssup object gives them one (probes tl.cpp, bf.cpp). One check on the 400 big look functions (c856): 2 nearer, 0 further, exact 22 = 22; 1,500 small 1 nearer, 1,114 = 1,114. (f) **Twin counter and linear compare** (`rcloop.reduce.cs`): an 8-byte twin of the index (set to 0 once in front, the same step, read only as `(s8)J`, not read between the two steps) is the index extended, the extension taken out of the loop by LurHoistConverts 10049d40; kept only when the sum rule then completes (ul2.cpp m1 exact). The copies are also compared as linear sums (`lin`: terms with their signs, constants added up) and a constant the expression optimizer moved in front (`s = s - 1 + t`) is accepted (ul2.cpp m4 exact). (g) **Review 12** (runs/low/review12/report.md): the guard check counts an 8-byte cast that changes a variable's sign and refuses a sum computed in 4 bytes on one side and in 8 on the other (cd2.cpp d3, d4, d5, d8 keep their guards; both were wrong on c834 already); `kw` merges no 8-byte casts where a shift, a quotient or a compare reads them; the `cz` forms check their neighbours; `unjoined` refuses a test that reads the pointer or a difference, a counter set more than once, a difference set in front of a block; `rcpow2` only for a signed x of up to 4 bytes (the 8-byte form for an 8-byte x).

**102.11 Objects in home slots, callees that leave registers alone, probe images, 1 January 2027 (afternoon).** (a) **An object in a home slot** (`rc/rclow.cs` objs, option slotobj): a local goes into a home slot from the slot's start (MdmInitParamShadowUsage 1008f910, ch18 18.3); an address that escapes from the middle of a slot whose front part is read or written as well is a member of one object over the slot, and the whole object leaves the function with it (ProcessOprGoingGlobal 100d0ba0 marks the base, 05.7.12), so its other members are stored in front of the call and loaded behind it. Probe runs/low/claude/leafold/ag.cpp ag5 exact (9 rows after the search before). The start at the slot's start: not verified in the code. (b) **Callees that leave scratch registers alone** (`rc/rcfn.cs` kills, knownby; `rc/rcsem.cs`, `rc/rclow.cs`, `rc/rclow.b.cs` killed; `rc/rctu.cs` static wrappers): LoAddCallScratchRegs 100be5f0 (ch13 13.53) gives the call of a known callee a register set of only the registers the callee changes, so the caller may keep a value in rcx, rdx, r8 .. across it. The routine asks for a callee symbol of class 4 with call-graph information: on probes (runs/low/claude/pa/kx/k1.cpp, k2.cpp) only `static` callees get it, not extern "C", not C++ linkage, not an anonymous namespace. The lifter took every call as destroying all scratch registers and dropped such a value (cs.cpp cs1 printed `return pure3(*p)` for `*p + pure3(*p)`, a wrong meaning); now a direct call of a function of the binary destroys the registers its code writes (its callees included; all of them for an import, a jump through memory or code that cannot be read), and a caller that reads a register a call left standing marks the callee, which rctu (RC_KNOWN) writes `static` in front of the caller. The narrowed set is used only where the code behind the call reads such a register before writing it (`rcfn.carries`, straight on through conditional jumps up to the next call, `ret` or `jmp`): a register nobody reads behind the call means nothing there, and leaving it standing tied unrelated values together (a byte set behind the call joined the register's older content, the registers left standing counted as arguments of the next call: on the 400 big look functions 21 further, exact 22 -> 20, until this). With the probe's program table, the library and RC_KNOWN: cs1, cs3 exact (5 rows each before). (c) **Probe images** (`rc/extbuild.cs`): undefined data (`extern int A[64]`) gets a data stub of 4 KB instead of a code stub, which the reader had read as a function (data_externs; ul.cpp k3 exact); `rc rcprog build` of an outside project or probe (RCEXT set) reads the DLL moved to the reader's base, so that the program table's addresses are the reader's. (d) **Vectorized loops** (`rc/rcloop.product.cs` unjoined): the difference of the two starts may stand in the loop without the pointer cast and the access may have the pointer first (vz.cpp z4, floats, 309 B: exact, 74 rows before); in a function with packed code a single stepped pointer is the joined counters' as well and goes back to the index, and 1-byte elements are written as subscripts, because only `a[i]` carries the product that the vectorizer takes for an element address (VECT_LoopIsGoodCandidate 10163320, 09.32; probes runs/low/claude/pa/kx/z3h.cpp, z3i.cpp: `*(a + i)` is not vectorized at all, `*(int*)(a + i * 4)` is): vz.cpp z3 exact (20 rows before), vb.cpp vb1 to vb4 exact.

**102.29 The exception side compared (`rc/rctab.cs`, `rc ehtabs`).** rccmp compares a function's own bytes; its unwind records, exception tables and pieces were not looked at (STATUS, "Gap of the check itself"). `rctab.of` compares them for a function whose own code is equal: every unwind record (range, prologue, codes, frame register, chain), the kind of handler, FuncInfo (magic, flags, place of the help slot), the states, the map from places in the code to states, try blocks and their handlers with the name in the type descriptor, the `__try` table, and the code of every piece. Places are compared as offsets into the function or into a piece; the address a catch block hands back is such a place. rccmp, rcbatch and all counts made with them are unchanged.
- **Control** (`rc ehtabs own FILE.cpp`): 13 own probes (objects, nested objects, a loop, `catch` by value, by reference and `...`, rethrow, a constructor with members, `new`, `__except`, `__finally`) linked to an image and compiled again: 13 of 13 equal. Changed on purpose with the function's own bytes unchanged: another type caught, another value set in a catch block, a filter in place of the constant 1: all three found.
- **Game, first texts, 24 to 900 bytes** (`rc ehtabs 120 20270101`, `400 77`; 508 different functions with C++ exception tables): code exact 330, tables and pieces exact too 276, so **54 of 330 (16 %) are exact in rccmp only**. 250 functions of any kind (`250 78 all=1`): 180 and 180, no difference.
- **What differs:** in 50 of the 54 the map from places to states: a state starts at another instruction. In 47 of them every call still sees the right state (only other instructions lie between, mostly the state is set earlier than in the game), in 3 two calls see another state (0x1425bd750, 0x142590050, 0x142590250: the state starts at 0x1b, in the game at 0x63). In 4 the code of a piece: 0x1425c4f40 cleans up another frame slot ([rdx+0x60] for [rdx+0x48]), 0x141d4d6f0 and 0x1425ad310 have another body than the program's 11 instructions, 0x141488b80 jumps directly where the program goes through its import table.
- **Limits:** __CxxFrameHandler3 and its /GS form count as one handler, and handlers other than C++ and __C_specific_handler are not told apart. A function whose own code differs is not judged.

**102.30 Where the state of an object begins (`rc/rcobj.cs` destructor, `rc/rcscope.cs` globe, built, local; switches `RCOBJ_front=0`, `RCOBJ_upto=0`).** The 50 different maps from places to states of 102.29 were not wrong marks (`rclow.states` has each at its place) but the raised text: statements that stand in front of a state had been written inside the object's scope. The code is the same, the table is not. These are forms of the front end, and the witness is the compiler on probes with known source: **not verified in the code**. The front end is decompiled in this project (`docs/frontend.md`); the routines that place the state (candidates DestroyBaseClasses 10067b60, the state stack and unwind 100cdac0) are not read yet.
- **front**: a destructor stores the address of its virtual table before it enters the state of its bases and members. Written by hand as the first statement of the body, that store comes behind the beginning of the state. Now the statements in front of the first state stay in the function, and the rest is the destructor of a class of its own, expanded behind them; the same for the exit function of a global object. Where a variable stands in both parts, the old form stays.
- **upto**: a local object's state begins behind its constructor. When something other than a store to the object stood between its first store and the state (`o = gl; gl = 99;`, a moved-from object set to 0), the constructor was written empty and all of it lay inside the state. Now everything from the first store up to the state is the constructor's, other objects by reference. Tried first; the old form when that is not possible.
- **Own probes** (`rc ehtabs own FILE.cpp read`; destructors with virtual tables, bases, members, a loop or a return inside, locals whose inline constructor also writes elsewhere): 15 of 15 equal in code and tables. The first 13 with both rules off: code 11, tables 6.
- **Game, first texts** (both rules off against on): the 508 functions of 102.29: code exact 330 and 330, tables too 276 and **326**. 400 functions drawn afterwards (`400 4242`, 24 to 1500 bytes), the 338 of them not in the first samples: code exact 213 and 213, tables too 182 and **212**. 250 of any kind: 180 and 180 both times. No function lost its exact code or its exact tables, and no difference in the map from places to states is left in these samples. Not run: `rc prove`, Windows (all under Wine).
- **Left:** the 4 functions of 102.29 in which the code of a piece differs are another matter and unchanged. Correction to 102.29: the state of 0x1425c4f40 covers four stores and no call, so the cleanup that names another slot is never run.

**102.31 `__try` from the scope table (2 January 2027; `rc/rcpe.cs` sehhandlers, `rc/rcfn.cs` scopes, fincopy, sehbr, sehmark, `rc/rclow.cs` sehcells, build, `rc/rclow.b.cs` framevol, `rc/rcread.cs` sehfilters, sehtry, sehfin, sehmerge, finbody; on by default since 2 January 2027, RC_SEH=0 off).** A function with `__try` has `__C_specific_handler` (or `__GSHandlerCheck_SEH`) as the handler of its unwind record, and behind the record a table of scopes: the first and the end address of each body, then 1 or the filter piece for `__except` (the piece of `__finally` for `__finally`), then the start of the body behind `__except` (0 for `__finally`). The handler is found by the debug file's name, the import or a linker thunk through the import slot. Inner scopes come before outer ones in the table (probe sk3; which routine writes the table: not read).
- **`__except`**: the body behind `__except` has no way in from the code, so the reader never reached it. The block in front of the `__try` body now gets it as a second way, taken on a mark `FUN_ed1N()` (N the scope's number). Where the body has more ways in (a jump from an earlier construct to its join, or the mark of an outer scope in front), an empty block in front of the body takes them all; outer scopes get their mark first. A mark `FUN_ed04()` stands where the body ends. The text step writes `__try { body } __except (f) { handler }`: from an `if`/`else`, or from an `if` whose one side leaves the function while the rest of the block leaves too. What the printer put into the body behind the end mark runs behind the construct.
- **Filters**: 1, or the expression the filter piece returns. The piece is read as a function of its own (pieces: EhGenFunclet 100988b0, EhMdGenFunclet 100989d0, 03.43, 03.44); its first argument is the exception's EXCEPTION_POINTERS and becomes `_exception_info()` (`#include <excpt.h>`). A piece whose text is more than one `return` over the first argument is not written; then the function is read without its constructs.
- **`__finally`**: the compiler leaves the body twice: as the piece the table names, and inline behind the `__try` body on the normal way. The inline copy makes the same calls in the same order as the piece. It ends behind the last of them, then behind as many stores as the piece makes after its last call. Marks `FUN_ed01/02/03()` give `__try { } __finally { }`. The copy is made before the optimizer by SehCloneFinally 10225950 (in preprocess_SEH 101a1db0; rebuilt and proven in `model/SetupSeh.cs` DuplicateFinallyBody): the __finally body cloned behind the end of the `__try` (0x56e) for the normal way, `AbnormalTermination()` in it (0x553 of intrinsic 0xd7) replaced by 0. So the inline copy is the same body optimized with the function, and a piece that reads its first argument (whether the exit was abnormal) has no copy of that read: such a piece is not taken (finbody). Where the copy ends is still found by the piece's calls and stores (RgnMdPrepFunclet 10112300 read as well: it prepares a piece's entry and frame).
- **Locals written in the body** (ProcessEhAliasing 1018acd0, 05.4.6: treated as address-taken). Each write of such a local is stored, also where nothing in the function reads the cell again; the handler, the filter and the `__finally` piece read it through the frame. Three rules follow:
  - A store to a cell above the callees' home area inside the body, the handler or the `__finally` copy is such a local, not the 5th argument of the next call (outgoing).
  - Every store into it that nothing reads stays, as a plain local, not volatile (framevol). A local that is never read at all keeps no store (the compiler drops it before 05.4.6; review 24, sz1).
  - A register variable whose every assignment is followed at once by `c = r;` (or by `c =` the same constant) into such a local c is c itself, when no other write of c stands between the assignment and r's last read. This is done only in texts without loops and labels.
- **The handler is entered from every call of the body** (an exception), while the lifter's way to it starts in front of the body. The data flow of the lifter (webs) also takes what each block of the body holds at its start, at each call and at its end into the handler. Passes behind it see only the printed `if`/`else`, so a local stored in the body and loaded in the handler region is read from memory there (an object of the frame). Without this, the handler returned the value from before the `__try` (runs/low/review23/vj.cpp t3, vv.cpp t1: a wrong meaning, found by the probe check). The scan for volatile locals goes on from the block in front of a body into the body.
- **Probes** `runs/low/claude/leafold/sj.cpp`, `sk.cpp` (first text, RC_SEH=0 -> on): sj1 8 -> 0, sj2 8 -> 0, sk1 8 -> 0, sk2 8 -> 0, sk3 (nested) 11 -> 0, sk4 (`__leave`) 11 -> 0, sk5 (return in the body) 5 -> 0, sk6 2 -> 0, sk7 (two in a row) 11 -> 0, sk8 (loop) 15 -> 10.
- **Review 24** (runs/low/review24/report.md, against the build of 10:18; 88 probe functions, its own comparison of main code, scope table and pieces, `sehcmp.py`). Fixed since:
  - The handler reads from memory (above).
  - Several marks on one instruction, and the end marks in the empty block in front of a body (two `__finally` in a row, sf5; `__finally` then `__except`, sz11).
  - The `__finally` copy's stores are matched by value and by global, and a copy that ends in a tail jump is not taken (sr14). A copy that lacks stores the compiler found dead in place (sr4, sr5; up to an empty copy) is marked short. Its `__finally` body is then the piece's own, read as a function: `*(T*)(a1 + D)` is the function's local at D minus the frame size (its frame comment), or a parameter's home. A whole copy stays, because it also carries what the function goes on with (sf9).
  - The merge also goes across loops where the local has no write but the copies (sz1: the `__finally` had read a register copy).
  - The handler's read of eax before any write is `_exception_code()` (sa4).
  - A callee that a filter declares otherwise is called through a cast (sz4).
  - The fork step stays off texts with `__try`.
  - **Every construct or none:** when a mark gives no construct, marks do not pair, or fewer constructs are written than the table has scopes, the function is read again without them (rcfn.Fn.SEHOFF). A construct left out would change what an exception does (sz6: a `__try` inside a handler).
  - After the fixes (build c971): 43 of 88 equal in main code, table and pieces (38 before). Against the option off: 61 nearer, 25 the same, 2 further, both with the right meaning: sl3 11 -> 13, where the merge still leaves two variables; sr14 1 -> 4, where the function's return type is read as `s4`.
  - The filter piece that hands the exception pointers to a callee (sk2) is written as a call without arguments. That compiles to the same bytes, because rcx still holds them.
- **Left**: sk8: the two locals of the loop are joined into one 16-byte object by the frame layout, so the frame grows (layer 18). A filter that reads a local of the function (through its second argument), `GetExceptionCode()` handed to a callee, and a callee that takes the EXCEPTION_POINTERS all stay unwritten.

**102.32 The local area ends at the security cookie (2 January 2027; `rc/rcframe.cs` cells, `rc/rcfn.cs` cookiecell; option ckarea).** StkStackAlloc 10091da0 lets StackPacking lay out the locals, then StkAllocateSecurityCookie 10091ff0 takes the cookie's place through allotemp 10047e30. That routine aligns the running end of the frame to the size's own alignment (8 for the cookie) and no more, so the cookie lies right behind the last local, and the rounding of the whole frame to 16 bytes comes above the cookie. The local area the frame partition cuts therefore ends at the cookie's cell, not at the multiple of 16 below it. Before, a 40-byte array under the cookie came back as 32 bytes.
- **Probes** `runs/low/claude/leafold/gs1.cpp` (`RCEXT_FLAGS="/O2 /GS"`): 4 -> 5 of 5 exact (b4, 55 B: 2 -> 0).

**102.33 Locals wanted behind setjmp (2 January 2027; `rc/rclow.cs` frame scan; only with RC_SJMP=1, option sjloc; not on by default).** GetFuncSetjmpInterf 101a59b0 (05.4.9 step 5) marks every local wanted behind a setjmp as address-taken: the setjmp writes it and every call it can reach reads it. Each write before such a call is stored, and each read behind the setjmp loads it, with no `&` in the source. With the setjmp's frame argument dropped (RC_SJMP=1, rcfn `_setjmpframe`), a frame cell below the return address that the function loads is read as such a local (an object of the frame); parameters' homes are not. Spill slots look the same and are not told apart.
- **Probes** (all files with setjmp under runs/low/claude/leafold, runs/low/review22, runs/low/review23; RC_SJMP off -> on, with the rule): 16 nearer, 2 further, 100 the same (sj3 70 B 7 -> 0, sjb t4 90 B 13 -> 0, sjg v1 to v3 exact, vv j1 64 B 7 -> 0).
- **Why RC_SJMP stays off (two wrong meanings):** review22/sjf.cpp h2 (17 B, `return setjmp(b)` with the buffer a parameter): the buffer argument and the returned value are lost once the frame argument goes. review23/vj.cpp j4 (88 B): values stored before the setjmp are forwarded into its second return. The setjmp must count as a write of the locals wanted behind it; the lifter takes it as an intrinsic that writes no memory.

**102.34 A sum the source kept in a variable of its own (2 January 2027; `rc/rclow.c.cs` joinsterms; option fvar, off by default).** FactVar 100aec40 joins multiples of one leaf across a sum, but not memory leaves. So when the fold would put a value `a + b` into a reader that adds or subtracts one of its terms again, and the bytes keep both, the source had the value in a named variable. The rule keeps such a value as a statement of its own, only where the two operations cancel the term (`(a - x) + x`, `(a + x) - x`). Its first form, with any repeated term, was off: on all probes 0 nearer, 4 further (review20/o.cpp o5, 134 B, 33 -> 38; o6, 121 B, 26 -> 34: `x + (x + x)` is the compiler's own expansion of `x * 3`). The cancelling form leaves o5 and o6 alone, but e1 (24 B) stays at 3 rows: the rule is not reached there (the two statements meet in another step). Still off.

**102.35 A loop the source entered twice (2 January 2027; `rc/rcloopgoto.cs`, a search step of kind `loop`; RCALT_loopgoto=0 off).** LgFindLoops 10072360 (06.8) gives a loop with two entries (a `goto` into its body) flag 1, and the loop optimizations of layer 11 leave it alone: no stepped pointer, no counted form. A later pass then copies the body's tail, where the `goto` came in, into the way of the `goto`, with the start value folded in. The bytes show one entry, a block in front of the loop that repeats the body's last statements, and a body that was not optimized. The step writes the `goto` back: an `if` block in front of the loop that ends in `v = K;`, and a loop body that ends with `v = v + d;` and as many plain statements as the block. The block becomes `v = K - d; goto L;`, and the loop body gets `L: ;` in front of those statements; the compile decides. Which pass makes the copy: not verified in the code (FgEarlyTailDup 1016b3f0 copies only the block in front of the exit, 14.24).
- **Probe** `runs/low/claude/leafold/te.cpp` te3 (77 B): 12 -> 9 rows after the search before, exact now (the step alone: 10 -> 0). te1, te2, fg.cpp o1, o2 unchanged (exact after the search).
- **Review 25** (runs/low/review25/report.md): the first form replaced the block without checking that it is the loop's tail; the search kept three wrong meanings (runs/low/review25/lg5.cpp n8 87 B: `f1(99)` of the block became the loop's `f1(i)`). Now every line of the block must equal the loop line it stands for, with the start put in for the variable (integer casts and terms a 0 makes empty taken out). te3 stays exact after the search; n8 after the search 9 rows, as without the step. An 8-byte counter keeps its `i64` (lg4 q2), and `do` loops are left out: a way into a `do` body changes when its test runs (lg5 n3).

**102.36 The search's cast step keeps addresses whole (2 January 2027; `rc/rcmut.cs`).** The step that turns a cast into its neighbour (`(s8)` into `(u8)` or `(s4)`) offered the 4-byte forms on an address as well: `f((u4)&v2)` cuts the pointer, a text of another meaning. The search kept it for runs/low/claude/leafold/fr.cpp fr3 (47 B) because its bytes came closer. The search log of a single process (`rc oneall LIST OUT SECS 1`) named the step. A cast in front of `&` now keeps 8 bytes: fr3 after the search 2 rows with the right meaning (1 row with the wrong one before).
- **79.2, 2 January 2027** (`RC_UNCOPYN=N`, a test switch, off): the exit that FgCodeMotion 10048d90 copies behind every case of a switch (20.97: at most 20 bytes with its `ret`) is joined without the constant proof when N or more ends of the function are that same end. runs/low/claude/leafold/sw5.cpp w2 (17,320 B): 966 -> 3 rows (`uncopy=all`: exact); runs/low/claude/xt/xt.cpp x12 (426 B): 30 -> 3. On the game it loses: N=3, 1,500 small 1 nearer 1 further, 400 big 3 nearer 11 further, 3 of them without a text (0x14052b180 1,128 B, 0x1405419a0 1,398 B, 0x141c077c0 1,775 B); `uncopy=all` as default: small 3/11, big 7/24. Which copies of an end were one end in the source is not told by the bytes of the ends themselves; open.

**102.37 Variadic callees: handed nothing, or the caller's own parameters (2 January 2027; `rc/rcsig.cs` live_in, `rc/rclow.cs` onwards; `RC_VARLIVE=0`, option/axis fwd).** MdmGenProlog 10092c80 stores the registers of the open parameters of a function with `...` to their home cells in front of everything else, whatever it was handed. `live_in` took these stores for reads and handed them up through calls and last jumps, so a function that reaches such a callee with r8 and r9 untouched got four parameters, and its callers passed what lay in the registers.
- **Rule**: a variadic callee (`data/variadic.json`, made by `rc rcsig variadic`; without the file the rule does nothing) is known to read its fixed parameters only.
- **The other form stays open**: a caller that leaves r8 and r9 alone hands on nothing, or its own third and fourth parameter. The call is the same. Where the two readings differ the search has the axis `fwd` ("" nothing, "1" handed on).
- **When the bytes tell** (probes, 1 to 4 parameters, 1 to 3 saved registers, with and without `/GS`, with and without an exception state): without a state the two forms save the same registers in the same places. With a state and all four parameters handed on the function keeps more registers and, under `/GS`, finds no home cell for them and pushes them all. No rule was made of this: the home cells depend on the rounding of the frame as well. **Not verified in the code**: which routine leaves the cell to the parameter there.
- **At the caller** the evidence is better: a register *loaded* for a callee that may hand it on is an argument, also when something else reads it in front of the call (`mov r9d, 4; lea r8d, [r9-1]`).
- **Probes** (own file, 19 functions): callers that hand on nothing, one, or all of their parameters, last jumps, callers of these, with a state, with a cookie: 18 of 18 callers exact. The variadic function with two fixed parameters itself is 6 rows off, as before.
- **Measured** (first texts, 1,622 functions with exception tables from five draws, each once; under Wine): code exact 1,035 -> 1,059, code and exception side 1,026 -> 1,050, none lost; 26 more nearer, 7 further (by 3 to 11 rows). Eight functions looked at where the first text is further: the search is back at the rows of before or fewer in all of them, and 0x14263cdf0 (222 B) is exact with `fwd` = 1. 250 functions of any kind: no change.
**102.38 Addresses of arguments calculated early (2 January 2027; `rc/rclow.c.cs` sooner; `RC_SOON=0`, option soon).** `lea rcx, [rbx+80h]` in front of `lea rdx, [rdi+80h]` is not `f(a + 128, b + 128)` but `q = a + 128; f(q, b + 128)`. Three facts:
- Schedule 100bf7e0 is not run on a function with exception states (gate in dop2_PreEncode 10092050, section 2), so the order of the bytes is the order of the list;
- a call calculates its arguments from the last to the first (29.8), so an address inside the call stands behind those further right;
- a variable with one reader goes back into the call (GoptSingleUseCopyProp 1010c770) unless a mark of kind 0x14 stands further down in its block (67.2). The end of an exception state is such a mark (0x581, 67.2).
The lifter keeps such an address as a variable; the decision is remembered, because the argument further right is in the call by the next round of `settle`.
- **Probes**, one per branch, read back from their own image (code and exception tables): address in the call, in a variable, with a negative offset, as the middle argument, two variables, the right argument in a variable, a global's address, a copy, no address further right, no state at all. 23 functions, 14 -> 18 exact, none lost.
- **Left**: `q = a + b * 8 + 16` and `q = *a` in front of an address further right (4 rows each); a state that begins behind the call (20 rows). Where no mark follows, q needs an assertion.
- **Measured** (first texts, 1,622 functions with exception tables from five draws, each once; under Wine): code exact 1,035 -> 1,044, code and exception side 1,026 -> 1,035, none lost; 2 more nearer, none further. 250 functions of any kind: no change.

**102.39 An assertion between an address and the call (2 January 2027; `rc/rcobj.cs` argwall; option `RCOBJ_argwall`).** In the order of 102.38 the address is still a variable although it has one reader, so something refused it. GoptSingleUseCopyProp 1010c770 refuses the pending definitions of a block at a tuple of kind 0x14 (1010caf9, 1010d0a1; 67.2). When a state ends behind the call, its mark is that tuple and the text has it already. When none does, the mark left nothing in the bytes: an assertion (tuple 0x58d), which GoptRemoveAssumes 10155fc0 takes out behind the first sweep (67.1). The reader writes `__assume(1);` behind the address.
- **Seen in the running compiler** (`rc rcil .. --at GoptSingleUseCopyProp:enter --at GoptRemoveAssumes:leave`): without the assertion `v = a + 24` is gone at the second entry and its sum stands between the arguments; with it the list is unchanged, and the tuple is missing behind GoptRemoveAssumes.
- **Probes**, a state that ended in front of the call, `v = a + 24; X; f(b, c, v, c, a + 48)`: the address stays in front for X = `__assume(1)`, a condition on another variable or on v, an assertion *behind* the call, a state that begins behind the call, a branch that is folded away later, `v = v ? v : v`. It goes back into the call for nothing, `{}`, `do {} while (0)`, a label, `if (0)`, `__noop`, an empty inline function, an empty scope object, and for an assertion in front of the address. With a state that ends behind the call all forms give the same bytes, and without any state the scheduler orders them.
- **What the bytes leave open** is the kind of the mark. An assertion is the form that leaves nothing else, and the game has them (67).
- **Measured** (first texts, 1,622 functions with exception tables from five draws, each once; under Wine): on top of 102.38 code exact 1,044 -> 1,062, code and exception side 1,035 -> 1,053, none lost, none further. 250 functions of any kind: no change.

**102.40 `return E;` inside an object's scope (2 January 2027; `rc/rcobj.cs` retin, `rc/rcread.cs` EMPTYSAVE; option `RCOBJ_retin`).** `D a(n); g1(n); return n + 1;` with an inline destructor: the source computes `n + 1` before the destructor, so the value is alive across the destructor's call and the allocator gives it a callee-saved register (`rc rcil .. --at NColor:leave`: `t131=ebx <- lea[n$1=edi+1]` in front of the destructor, `eax <- t131` behind it). LateGlobalOptimize 1007bac0 rewrites the copy into the result as the `lea` itself at the copy and takes the first one out (`--at LateGlobalOptimize:enter` / `:leave`; PpSsaRewriteByLea 100e7fc0, PpSsaMoveUseUp 100763a0, ch19a 19a.28, 19a.29). The frame and its saves were fixed before (dop2_CodegenUpdate 10092120: MdmCalculateFrameInfo 1006c4c0, MdmInsertEntryExit 100922a0, in front of dop2_CodegenFinish 10091c90, section 1), so rbx is saved and never used. The same text with the `return` behind the scope computes the sum behind the destructor and saves one register less.
- **Rule**: in a function with exception states that saves a register no instruction uses (`rckeep.empty`; head mark `// empty save`), a `return E;` right behind an object's scope goes into the scope, in both printer paths (`Raise.object`, `Raise.local1`), when E is pure (`Raise.pure`): it reads no memory (no load, no global, no variable in the frame or whose address is taken), calls nothing and cannot fault (no division). For such an E the two places give the same bytes whenever the empty save has another cause (review 26: rb7 and rb8, 68 B, the return outside and inside, same bytes); for any other E the empty save proves nothing about the return (review 26: an empty save from `int t = n + 1; g1(n); f1(t);` in front of the scope moved `return G;`, `return *q;`, indirect, virtual and atomic calls in front of the destructor: 8 wrong meanings, all of them with fewer rows; fixed, each back at its rows without the rule).
- **Probes** (C++ linkage, see the correction in docs/BACKWARD.md, 03 exceptions): `runs/low/claude/leafold/ehc.cpp` ehc2 (53 B) 7 rows -> exact in code and tables, ehc1, ehc3, ehc4 stay exact; `runs/low/prs3/ret/inner.cpp` (cl /O2 /EHs): `inner` (return inside) gives the original's bytes with the empty save, `outer` the reader's old bytes.
- **Not verified in the code**: that the empty save in a function comes from this value and not from another one the late pass took out (a pointer variable, rckeep); for a pure E the place makes no difference to the meaning.

**102.41 Ways out of an object's scope inside both arms (2 January 2027; `rc/rcscope.cs` facts, closed; options `RCOBJ_facts`, `RCOBJ_closed`).** `D a(n); { D b(n); if (n) return g3(n); g1(n); } return 0;` (C++ linkage, /EHsc): the way that returns and the way that falls out of b's scope each have b's destructor at the end of their own arm, and both run into the tail shared by the two returns (a's destructor, the return; FgCppDestructorMerge 10166760, row 03 exceptions). Two things stopped the printer:
- **The constant of the test.** On the way where `n == 0` the optimizer has put 0 in n's place, in the expanded destructor as well (`f1(0)`; GoptDetermineCondition 100a3fc0 with the artificial assignments of GdfInsertArtificialAssigns 10060140, row 10 facts). `ways` now carries the members' last values into the arms of `if (x == c)` / `if (x != c)` with c for x where the test says so (`facts`).
- **Nothing falls out alive.** When every way through the region passes a way out of it or ends the function, no copy of the destructor has to stand behind the region (`closed`), provided nothing but assignments of pure values to register variables stands behind the destructor's copy on those ways: the printer writes those statements inside the scope, in front of the destructor (review 26: `{ D b(n+1); if (n) return g3(n); g1(2); } g1(3);` got `g1(3)` in front of ~b, `G = 5` in front of a destructor that reads G: 5 wrong meanings; fixed with `effrest`, each back at its rows without the rule).
- **Review 26** (fresh agent, runs/low/review26/report.md, own probes r26a to r26f): `facts` gave no wrong meaning; with the fixes ehc2, rb7, rb8 exact, ejc2 6, fc1 6, fc4 5, fc8 11, cl7 6, ce4 5 rows kept. Older failures it met (not from this change): two objects of two ways in one frame cell nested as one (ra1, ra2, ra5, ra9 to ra11, C2143); ct5 and ct11, marks left in a comma list (fixed: `rcobj.flat` MIDDLE).
- **Probes** `runs/low/claude/leafold/ejc.cpp` (C++ copy of ej.cpp): ejc2 (87 B) 13 -> 6 rows in the first text (objects printed; what is left is the shape of the two returns), 2 after a search of 60 s; ejc5 (90 B) gets its object as well: 13 rows, 12 after the search; what is left there is the inlined constructor's parameter, a copy of n that the destructor reads on the normal way (layer 04, the inliner's temporaries): open.

**102.44 Destructors the source only declares: imported ones and arrays (2 January 2027; `rc/rcobj.declared.cs`, one line in `rc/rccmp.cs`; option `RCOBJ_declared`).** The function that runs a destructor while unwinding is finished at once, without the optimizer (EhMdGenFunclet 100989d0, `model/Funclets.cs`: Lower, NColor, FgDoLateFlowOpts, LoFinalLower, LoFinalRunAtEnd). No inliner runs in it, so the cleanup piece holds the very call the front end wrote. The printer gave every object `__forceinline ~S() { FUN((s8)this); }`: expanded in the main path, hence the same code, but the piece is a jump to `~S`. For a plain function nothing shows, because the class name carries the destructor's address and the comparison takes `~S` for it. Where the call itself is another one, the tables differed:
- **Imported destructor**: the game's piece is `mov rcx, [rdx + N]` / `jmp [slot]`. The class now declares it, `__declspec(dllimport) ~S();`; `rccmp._sym_addr` reads the address in `__imp_??1..` as that of the slot.
- **Array**: the game's piece calls `__ehvec_dtor(place, size, count, destructor)` in a frame of its own (11 rows and an unwind record; ours 2 rows and none). The class is now the element, `struct A { char b[size]; A(); ~A(); }`, and the member or variable an array of it, `A m0[count]`. Statements in front of the constructor's helper call go into a member of one byte in front of the array. One class for each size and destructor: with a class per use `main` of the probe went from 2 to 18 rows, because the original reads the one destructor's address twice and keeps it in r14. An array with too little room in its class, or whose class is named in more than one place, stays as it was. That the front end writes these calls of the helper: not verified in the code, shown on the probes.
- **Probe** (C++ linkage, /O2 /EHsc /GS-; callees that may throw; `rc ehtabs own FILE read`, off -> on): an imported member, array members destroyed, built, built behind other members, in front of another member, built and destroyed by one function, an array in the frame, a plain object as control. 20 functions, code equal 16 = 16, tables equal too 6 -> 16; the four others keep their rows (arrays in the frame that are built there as well, p8 to p10, 12, 17, 17 rows; main 4).
- **Game** (`rc ehtabs at`, off -> on, all 23 functions with such a piece, found by reading every cleanup piece: 19 with arrays, 4 with imported destructors): code exact 8 = 8, none lost; tables equal too 0 -> 8 (0x141488b80, 0x141488c50, 0x141489730, 0x141d48dd0, 0x141d4d300, 0x141d4d6f0, 0x1425ad310, 0x1428fe4d0). Of the 15 others 13 keep their rows, 0x14264af60 62 -> 35, 0x14264b2a0 37 -> 47: an array in the frame, where the call of `__ehvec_ctor` with its five arguments is right now (before: a constructor with one) and the variables behind it take other registers.
- **Still open** (code exact, tables not): 0x1425c4f40, 0x1425c8070: the piece takes its pointer from a frame cell (rsp + 0x48) no instruction of the function stores to, and the printer takes the parameter a0 for it, the wrong object. 0x141d47120: the same four states in another order (the game numbers the way with two objects first), probably the order of the branches in the source; not verified in the code.
