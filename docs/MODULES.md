# Modules and scripts

Made by `bin/rc modlist` from the first sentence of each file. The full description: `bin/rc NAME --help`, or at the top of the file itself.

## The reader

| Module | Purpose |
|---|---|
| `rcread` | the reader built from the stages: bytes -> lifted list (rclow) -> optimizer undone (rcun) -> C++ (rcil2c), then the choices the bytes leave open, each tried on the real compiler, many at a time (rcbatch). |
| `rclow` | stage C of the reverse compiler: machine code back to a list the optimizer could have ended with. |
| `rcsem` | Own semantics of the instruction subset cl 17.00 emits, as an SSA VALUE graph (no third-party lifter). |
| `rcflow` | Statements, structured control flow and the final text for rcdec. |
| `rcfn` | Game function as data for the reverse compiler: instructions (own operand records over capstone), basic blocks, stack-pointer offsets and the frame's memory objects. |
| `rcvar` | one variable or two, a value held or read again (rules on the lifted statement list, methods of rclow.Lift) |
| `rckeep` | pointer variables that the late peephole took out again |
| `rcloop` | the optimizer's loop phase undone, and a probe table that asks the compiler what this phase does. |
| `rcmem` | the memory places in a printed line (rcil2c / rclow text) and the compiler's rules about them. |
| `rcsub` | pointers to a part of an object that the code shows only by a register which is saved in vain. |
| `rcszo` | the way back from SizeOpt 10143160, which runs after the optimizer and makes compares and masks narrower. |
| `rcvec` | which instruction the compiler makes of each _mm_* intrinsic, asked of the compiler itself. |
| `rcun` | stage B of the reverse compiler: the optimizer's instruction list back to a list the front end could have made. |
| `rcil2c` | IL0 of one function (rcil0.capture) -> flat C++ text that compiles back to the same IL0. |
| `rcprint` | stage A of the reverse compiler: the compiler's first instruction list (IL0, rcil0.capture) -> flat C++. |
| `rcalt` | alternatives of the reader (rcread) that change the flow of the printed text. |
| `rcsched` | statement exchanges called for by the scheduler's order (inverts the tie rule and the static priority of SchComputeStaticPriority 100e65c0 / SchAddToReadyList 100e5ea0: among nodes of one priority the earlier position wins). |
| `rctype` | the type of one variable (or parameter) changed as a whole: its declaration, every definition, every use. |
| `rcways` | arrangements of if / else / goto / return in the source that end as the same blocks (alternatives, see rcalt). |
| `rccall` | the calls of a printed text, their arguments and results in the other forms the source may have had (alternatives: functions Src -> Src or None, listed by `alternatives`) |
| `rcwhole` | neighbouring member copies of a printed text put back into one struct copy. |
| `rcbatch` | many texts in one run of the real compiler, each compared with the game's bytes. |

## The search in two levels, and the questions to the model

| Module | Purpose |
|---|---|
| `rcplace` | Level 1 of the way back, place by place. The text's machine code and the program's are paired by what they calculate (rcrun.partners); |
| `rcrun` | do two machine codes do the same? Both are run by a small interpreter in the same made-up memory: a place nobody wrote holds a value that depends only on its address and the seed, a call is an event that gives back a made-up value and may have changed every pl |
| `rcuninl` | The inliner undone from the program's own functions (chapter 04, rc_passes.md 99.8). |
| `rcvars` | which reads go through a variable of their own. |
| `rcobjs` | The register allocator asked backwards for a text that is compiled already (NColPrioritizeCandidates 10184d70: a value of a class type is served in front of all whole numbers). |
| `rchidden` | Level 2 of the way back, the part around the model: our text is compiled, the compiler's own list in front of the register allocator (NColor 10066390) goes into the solver (ColorWhy.solve) with the machine code as the wish, and the steps it finds are written i |
| `rcback` | the text after the answer of a pass that was asked backwards. |
| `rccopy2` | The copies and repeated expressions asked backwards for a text that is compiled already (model/CopyWhy.cs). |
| `rcinl2` | The inliner and the scopes of the front end asked backwards for a text that is compiled already (model/InlineWhy.cs). |
| `rcflow2` | Block order, shared ends and jump-free choices asked backwards for a text that is compiled already (model/FlowWhy.cs). |
| `rctriple` | small float vectors in a printed text. Three loose floats that are calculated alike from neighbouring places (offsets +0, +4, +8 of the same bases) were the members of one object. |
| `rccallee` | Library functions the compiler knows by name. |

## Functions with exception tables

| Module | Purpose |
|---|---|
| `rceh` | the C++ exception tables of the game's functions (FuncInfo of __CxxFrameHandler3): states, what unwinding a state does (funclet: destructor of a frame object, delete of a new block, inlined body), and where the states hold in the code |
| `rcobj` | the reader's flat text written with the objects the compiler's exception tables name; `rcobj.declared.cs`: imported destructors and arrays as the source declares them (102.44) |
| `rcscope` | local objects, temporaries and results whose destructor the inliner has put into the main path (part of rcobj.Raise) |
| `rcdtor` | the expansion of a destructor taken out of the main path |
| `rcjoin` | one call the compiler made of two |

## Game, compiler and comparison

| Module | Purpose |
|---|---|
| `rcpath` | the one place that knows where things lie (all other modules ask it). |
| `rcbase` | small helpers shared by the reader's tools. |
| `rcpe` | The game image as data: bytes of a function, its unwind record and whether it has C++ exception handling. |
| `rccl` | The real compiler as an oracle, stock or with single passes switched off by a byte patch of c2.dll. |
| `rccmp` | The exact comparer: a compiled function (listing + object file of rccl) against the game's bytes. |
| `rctab` | The exception side of a function compared, next to `rccmp`: unwind records, C++ tables (states, places, try blocks, types), `__try` tables, and the code of every piece they name. Asked only for a function whose own code is equal. |
| `rccoff` | COFF object reader for the comparer: sections, symbols and relocations of an x64 .obj written by cl. |
| `rcintrin` | which number c2 gives each compiler intrinsic (tuple opcode 0x553, number at +0x48). |
| `rcsig` | Signatures for the reverse compiler: which argument registers a callee takes. |
| `rctruth` | the stored true texts of game functions, and the first one that verifies byte-exact. |
| `rcext` | other projects compiled with the same compiler as a test set of the reader (their sources are known). |
| `extbuild` | the eleven open-source projects that serve as a second test set: where their sources lie, how they are compiled with the game's compiler, and how one DLL with a debug file is linked from the objects of a project (rcext reads the result). |
| `cppprobe` | tiny C++ functions that each use ONE construct (statements, operators, casts, member access, calls, loops, switch, SSE intrinsics), compiled with the game's compiler and flags -> a table to read both ways: construct -> machine code what the compiler makes of e |
| `pdbfull` | The full PDB of the 2019-10-20 PC development build (PC_PDB_2019, allowed by the standards for names and layouts): per-function skeletons for the prompts (owner 2026-12-04). |
| `devcalls` | the callees' real signatures, from the 2019 dev build (local/game/pc_dev_2019/Fallout4.exe + Fallout4.pdb, private, never packaged). |

## Looking into the real compiler

| Module | Purpose |
|---|---|
| `c2read` | Compact reader for the decompiled compiler (local/c2decomp/fn, local/c1decomp/fn). |
| `c2asm` | disassembly of one function of the compiler back end (c2.dll, 32-bit), call targets named. |
| `rctrace` | the real compiler under the Win32 debug API, with Python hooks at c2.dll functions. |
| `rcil` | the compiler's own instruction list (tuples) of the function being compiled, read at pass boundaries. |
| `rcil0` | the compiler's instruction list as the optimizer receives it (IL0), captured with its symbols. |
| `rcforce` | the real compiler with single decisions turned round, to find out which decision the game's code needs. |
| `rcfire` | the firing record. Which routines of the real compiler act on a piece of source. |
| `rcprov` | the provenance record. For every emitted instruction of a compiled source: which routines of the real compiler created its tuple and rewrote it, in order. |
| `rcfork` | where two compiles part. |
| `rcfix` | stage B of the reverse compiler: the fixed-point test. |
| `rcncol` | what the real register allocator (NColor) saw and decided, read out of the running compiler. |
| `rcstack` | the compiler's frame-slot decision (StackPack) recorded from the running compiler, an exact model of it, and the inverse: what a source must change so that two locals swap their places in the frame. |
| `rcwrap` | where the compiler saves callee-saved registers LATE (shrink wrapping), recorded inside the real compiler. |
| `rcreg` | why a text with the right instructions gets other registers than the game. |
| `rcord` | the scheduler's own record of a compile, laid beside the game's order. |
| `rcframe` | the frame of a game function read backwards through StackPack (rc_passes.md section 9). |
| `rcfold` | register or memory operand? The allocator's fold decision for every candidate, recorded inside the real compiler (own tracer). |
| `rcfact` | FactCanonSort seen from inside: operands of each sorted node with kind, key, symbol id and name, before / after |
| `rcsymids` | symbol numbers (sym+0x20) of every named symbol of each function, as the optimizer first sees them |
| `rcalloc` | the compiler's symbol-number timeline for one function: every SymAlloc / SymFree of the running compiler with the pass that asked for it. |
| `rcpool` | the compiler's symbol-number pools, replayed: what number every symbol gets, and what numbers they would get if extra symbols were allocated at some point (a dead local, another inline expansion ...). |
| `rcchain` | operand order of commutative chains (GlobalOptimize: Factoring / FactCanonSort), recorded from the running compiler, recomputed with the rule read from the compiler's own code, and turned round. |
| `rclw_scan` | the sorted INTRINSIC nodes of a recorded function (rcchain --lw records): per source line the operand keys, whether the compiler moved the operands, and whether the order is a tie on rank and count (then the 16-bit hash, i.e. |

## Tests and working copies

| Module | Purpose |
|---|---|
| `rcbench` | the acceptance test of the reverse compiler core (rcdec). |
| `rcopen` | which of the compiler's decisions does the reader still read wrongly? |
| `rccopy` | a working copy of the program for one agent or one experiment, so that several can change it at the same time. |

## Older reader v14f and its analysis tools (still used by the tests, not developed further)

| Module | Purpose |
|---|---|
| `rcdec` | own decompiler from the game's bytes to compilable C++, built on VALUES (rcsem), for the reverse compiler. |
| `rcemit` | C++ emission for rcdec: types, expression trees, statements, structured control flow. |
| `rcsearch` | the candidate search of the reverse compiler (rcdec) with a two-level score. |
| `rcpairs` | the place catalogue. Where, and why, the reader's text compiles to other instructions than the game's. |
| `rccat` | what the bytes -> source reader (rcdec) writes differently from a known source, place by place. |
| `rcdefects` | what still differs in the non-exact functions of a benchmark sample, grouped into classes. |
| `rcstage` | two sources of one function compared INSIDE the compiler, pass boundary by pass boundary. |
| `rcwhy` | a draft against the game's code, allocator decision by allocator decision, inside the real compiler. |
| `rcblock` | what a differing straight-line region COMPUTES, game against draft. |
| `rcnum` | how many dead locals put the operands of commutative operations in the game's order. |
| `rcflip` | the forced-order oracle: which operand lists must be the other way round for the game's code. |
| `rcconst` | corpus scan of the game for callee-saved xmm registers that hold nothing but a constant. |

## Others

| Module | Purpose |
|---|---|
| `rcagg` | aggregates in a printed text: objects returned by value, struct copies cut into fields and fields put into structs, objects built on the frame and copied whole, 16-byte copies written with load / store intrinsics. |
| `rcargs` | the values handed to an expanded function that sets members. |
| `rcclean` | no description |
| `rccrt` | parameters and return type of the functions of the C runtime library that a program imports by a plain name, which tells nothing about them. |
| `rcinl` | forms of the source that only an expanded call leaves (area inl, tables in agents/inl/notes.md) |
| `rcmut` | one type of the text exchanged for a neighbour, at every place that names one: variables, parameters, the result, the declarations of called functions, casts, loads. |
| `rcname` | variables without a name. |
| `rcoracle` | the search of rcread guided by a known source, to test the search itself and nothing else. |
| `rcpoint` | float code on points and vectors (NiPoint2 / NiPoint3 / colours). |
| `rcroll` | the way back through complete unrolling. LurDetermineDoUnrollAmount 10086ac0 asks LurCompletelyUnroll 101a0370 first: a loop whose count is known and at most 10, with at most 44 operations and 4 blocks, becomes straight code (LurCompletelyUnrollLoop 10172e90): |

## scripts

Measuring and looking (compilers/msvc2012/scripts). They run from any folder: `bin/rc NAME ..`; results go to `runs/low/`.

| Script | Use |
|---|---|
| `ablate` | ablate LIST OUT NAME:VA=HEX+VA=HEX ..: what a pass of the compiler costs the way back. |
| `addrtest` | addrtest N SEED [MIN MAX]: variables that hold `x + C` (an address): named (as now) against written at every use, each also with the named pointers the kept order calls for (rcsched.locks) |
| `addrwhy` | addrwhy TEXTS.json [n=N] [skip=N] [budget=SEC] [show=N] [procs=N] [out=NAME] or addrwhy ADDR .. |
| `altcount` | altcount FILE.jsonl MIN MAX [N] : how many single changes the best text of a missed function offers, how many of them lie at the rows that differ, and how long the compiler needs for one text |
| `asked` | asked OUT @LIST FOLDER: measurement only. |
| `asktest` | rc asktest ADDR FOLDER [N]: the first N steps of a text of FOLDER (rcplace) asked of the allocator model one by one and in one compiler run: are the verdicts the same, and what does a question cost |
| `asm` | asm ADDR [FROM TO] \| list=FILE: the instructions of a function of the game, or of all whose addresses stand in the file (one "== ADDR" line in front of each) |
| `asmof` | asmof FILE.cpp [NAME ..] [flags=/O2,/GS-,..]: machine code the real compiler makes of a probe file, one line per function and block of up to 6 instructions (names as in the source) |
| `asmtext` | asmtext FILE.cpp [FLAGS..]: every function of a source file as the real compiler makes it |
| `atdiff` | atdiff ADDR [CONTEXT (-1: only the number of different lines per pass)] [SKIP = different lines to pass over] [ROUTINE ..]: known source against its printed text: the first pass of the optimizer behind which the two instruction lists differ (statements without |
| `atpoint` | atpoint FILE.cpp FUNCTION POINT.. [--flags "/O2 .."]: the instruction list of a function each time the compiler passes a point (ROUTINE:enter or ROUTINE:leave) before its first GlobalOptimize; |
| `audit1` | every option / alternative of the reader whose code names no compiler routine in its method, comment or notes |
| `axt` | axt ADDR axis=value ..: first text with these choices: rows, text, differing rows |
| `backask` | backask FILE.txt:ADDR \| ADDR ..: the scheduler asked backwards (rcback.order, Schedule 100bf7e0) for finished texts or first ones: every stretch in another order, the changes that would settle it with the statements they name, and whether the reader can write  |
| `backfirst` | backfirst NAME OUT [max=ROWS] [n=N]: the misses of a sample (runs/low/NAME.json, made by `first`), each first text put through the passes asked backwards (rcback.settle): no search, only the answers of the pass. |
| `backorder` | backorder FILE.json KEY,KEY.. [n=N] [out=NAME]: functions whose first text gives the right instructions in another order (FILE: key -> [[rows, size, address], ..]): the scheduler asked backwards (rcback.order), its answers written into the text, compiled and c |
| `backproof` | backproof FOLDER SAMPLE..: the texts the way back printed (`BACK_TEXT=FOLDER rc prove BytesToCText SAMPLE.. |
| `banerjee` | banerjee FILE: runs model.Banerjee on the cases of a file, for the comparison with the compiler's own routine (runs/low/main/banerjee.py). |
| `bareexit` | bareexit OUT [OPT=VALUE ..]: functions of a sample of `first` with an exit that holds nothing but the epilogue and is only reached by falling through a conditional jump: result type of the first text and rows |
| `best` | best TAGS ADDR [full]: the best stored text of a function with its differing rows |
| `bigskel` | bigskel OUT [MIN MAX [N]]: for the misses of a first-text run (first writes OUT_skel.json): instructions left when registers, frame offsets and order are ignored over the whole function, and which of them are too many / missing, counted once per function. |
| `births` | births SAMPLE\|ADDR.. [LO HI] [text=FILE.json] [out=NAME]: which pass made the instructions that the text has too much. |
| `both1` | both1 TAGS ADDR [ctx]: stored best text and its differing rows |
| `bytetest` | bytetest N SEED [OPTION=byte]: random functions whose first text the byte rule changes: rows with and without |
| `ccmap` | the map of the compiler: every routine of c2.dll that runs for the known sources, in the order of the compiler, with its reading status. |
| `cellkind` | cellkind OUT @LIST\|SAMPLE ..: known functions, TEST SET: every cell of the local area with what the registers know of it (rclow.Lift.mirrors) and what it is in truth in front of StackPack::StackPacking 10091a70: a value the allocator put there ("spill"), or so |
| `chkal` | chkal N SEED [RUN]: alignment of the frame objects the layout search has chosen: objects whose place needs MORE alignment than MdmSizeBasedAlignment 10197f60 gives their size (a hole in front of them), objects with LESS, and cells of 16 bytes that do not stand |
| `chkcopy` | chkcopy N SEED [RUN]: struct copies inside the frame through xmm registers (CgiMemcpy 10152e80, CgiUnrollBlockIntrin 10151a10, CgiUnrollXMMBlockIntrin 10153030): a cell read into xmm and stored into another cell of the frame, joined where the distance is the s |
| `chkcross` | chkcross N SEED [RUN]: the places the lifter takes for a crossed choice (FgCrossJumpRemove 100b58e0), by the kind of the two arms |
| `chkgrep` | chkgrep N SEED REGEX [RUN] [k=v ..]: first texts of a random sample that hold a pattern, with the rows of the run |
| `chkhl` | chkhl N SEED [RUN]: cells of the fifth and later parameters that are loaded into a register and filled again with the same value in one block: a local in the home of the parameter when the load stands on every way (MdmFlagUnsafeForStackPackParams 10072750), el |
| `chkhome` | chkhome N SEED [RUN]: where the bytes contradict the plain-read rule of MdmFlagUnsafeForStackPackParams 10072750 and the cell order of ColorStackElements 100e1b40 on the text the lifter prints. |
| `chklives` | chklives N SEED [RUN]: frame objects (more than one cell, address handed out) whose bytes are written anew while nothing of the old contents is read any more: number of lives, with the rows of the run chklives show ADDR ..: the lives of every object of a funct |
| `chkneg` | chkneg N SEED [RUN]: `add r, -C` (C > 0) of the bytes by the instruction that made r (setcc, lea, load ..), with the rows of the run |
| `chkprt` | chkprt FILE.cpp [show=1] [NAME ..]: round trip of own functions through the printer: the compiler's first list of the file -> text -> compiled again: are statements, operations, alias numbers, flow graph and code the same (`rcprint rt` for a file of one's own; |
| `chkpun` | chkpun N SEED [RUN]: frame cells that are a plain variable to the lifter (slot or home of a parameter, no address taken) and are accessed through registers of both classes (written from xmm and read into an integer register, or the other way round), or in two  |
| `chkqa` | chkqa N SEED [RUN]: conditional moves with an address constant in one of their registers (QuesTryCMovPattern 100468b0, AddrModes 10062620), by the kind of both sides |
| `chkset` | chkset N SEED [RUN]: `setcc r8 [; mov [cell], r8]; |
| `chktext` | chktext ADDR FILE.. : compiles edited texts against the bytes of a function: rows and differences; |
| `chktj` | chktj N SEED [RUN]: jumps out of a function (a last call that became a jump, LoFinalTryCallRetToJmp 1016cba0) with a store into a cell of the own fifth or later parameter in the same block that nothing reads any more: the fifth or later argument of that call. |
| `chktruth` | chktruth ADDR.. : which of the functions have a verified true source (address, name) |
| `chkups` | chkups N SEED [RUN]: 16-byte accesses to the local area by unaligned moves: how often, at which offsets, alone or next to aligned ones, exact or not, and the object the lifter puts them into |
| `chkwho` | chkwho FILE.cpp NAME: whichopt for a function of an own probe (made by `readown` before): which option of the lifter, set to 0, changes its first text, and the rows with it |
| `chkwide` | chkwide N SEED [RUN]: places where a register is loaded with the constant that a compare in front proves it to hold (MdmGetLoadedImmed 101410b0, MdmRemoveOrModifyDef 101414d0 leave the load only when it is wider than what was compared): widths, whether an exit |
| `classlist` | classlist OUT CLASS[,CLASS] NAME: addresses of first texts (runs/low/OUT.json) of a miss class (order, registers, structure 1-2, ..) -> runs/low/NAME.json |
| `clus` | clus FILE MAXROWS [TOP]: groups of the differences of near first texts, by single difference (each function counts once per form) |
| `clus2` | clus2 OUT TOP [MINROWS MAXROWS]: misses grouped by the normalized differing rows (addresses, numbers, registers' names kept by class) |
| `cmpb` | cmpb OLDTAG NEWTAG SAMPLE..: two benchmark runs of the whole reader, function by function |
| `cmpf` | cmpf OLD NEW: two result files of `first` compared: exact, gained, lost, rows, by size class |
| `colorcause` | colorcause OUT @LIST FOLDER [SECONDS]: the texts of a folder (ADDR.cpp): which single hidden property of the list in front of the register allocator gives the registers of the machine code (ColorWhy.cause)? A question from the bytes alone |
| `colorder` | colorder FILE.cpp NAME [NAME ..]: the values of a probe function in the order the register allocator takes them (NColProcessCandidate 10068300, at its first call): priority, first and last instruction, symbol words, whether its address is taken |
| `colorhow` | colorhow SAMPLE.. [out=NAME]: how the register allocator chooses in known functions (the model at NColDeterminePhysregAvail 10069570, proven): for each choice the registers it passed over, and by which rule |
| `colorwhy` | colorwhy FILE.json KEY,KEY.. [n=N] [show=N] [out=NAME]: functions whose first text gives the right instructions with other registers (FILE: key -> [[rows, size, address], ..]). |
| `combo` | combo OUT @LIST FOLDER [SECONDS]: do two steps together solve what no single one does, when one of the two leaves the finished code as it is? Level 2 (rcplace.registers) pairs only steps that change the code. |
| `copies` | copies OUT @LIST FOLDER: for the texts of a folder, how many steps there are, how many of them make the same change at several places, and how long the listing takes; |
| `copyborn` | copyborn OUT SAMPLE\|ADDR\|@LIST ..: known functions: the copies between two variables that stand in front of the register allocator (NColor 10066390), for the true source and for our first text: which pass made each one (births), how often its two variables are |
| `copywhy` | copywhy TEXTS.json [n=N] [skip=N] [budget=SEC] [show=N] [procs=N] [out=NAME] or copywhy ADDR .. |
| `crosstest` | crosstest N SEED [MIN MAX]: the inverse of FgCrossJumpRemove on every place it fits: rows of the first text without it (0), with it behind the compare only ("") and everywhere ("all"); |
| `datasym` | datasym [out=DIR]: every data symbol of the game's debug information with its address: public names (S_PUB32) and typed globals / statics (S_GDATA32, S_LDATA32, also those of the module streams) -> data/flt_datasym.json {"lit": {addr: name}, "sym": {addr: [nam |
| `ddshow` | ddshow ADDR.. : the dead definitions of a function with the instructions around them (deaddef's liveness) |
| `deaddef` | deaddef N SEED [first=first6] : register definitions of the game's code nobody reads (liveness over the whole function), by instruction and by what follows. |
| `deadload` | deadload N SEED : loads whose register is written again in the same block without a read in between (dead loads of the game's code), by register pair |
| `decisions` | decisions OUT PROJECT:ADDR\|PROJECT@FILE\|PROJECT@FILE.jsonl ..: which decisions of the compiler the reader's text does not repeat. |
| `decsw` | decsw N SEED [MIN MAX]: functions with a subtract chain (`dec r; |
| `divide` | divide OUT @LIST FOLDER TO [nearer]: the frame variables of every text divided into separate objects where the frame stays right (rcplace.divided); |
| `doccheck` | files, folders and commands that the documents name but that do not exist (examples and old names remain) |
| `drows` | drows TAGS ADDR..: only the differing rows of the best stored texts |
| `dupes` | dupes [all]: names that stand for two things in this program and that the compiler lets pass: a script with the name of a module (`rc NAME` finds only the module), functions of one class with the same name and the same number of parameters; |
| `echo` | echo N SEED NAME [MIN MAX]: directed repair of first texts, no known source needed. |
| `ehforms` | ehforms OUT WHY [N]: exception functions of a first-text run that got no objects for the reason WHY, by the code of their clean-up pieces: offsets, addresses and constants left out; |
| `ehrun` | ehrun funs\|pieces\|both N SEED OUT [OLD]: first text of N random functions with exception tables (24-900 B, catch pieces left out) or of N random pieces, compiled and compared -> runs/low/OUT_funs.json, OUT_pieces.json (format of first); |
| `ehtabs` | ehtabs N SEED OUT [LO HI] [all=1]: first texts of N random functions with exception tables, and of those with exact code how many have equal tables and pieces too (`rctab`); ehtabs at OUT ADDR..: the functions at these addresses; ehtabs text ADDR FILE.cpp ..: texts written by hand for one function; ehtabs own FILE.cpp [TEXT.cpp \| read]: control on own probes |
| `ehshare` | ehshare OUT: exact share of the functions with an exception table by the kinds of their unwind actions, projects and game (first2) |
| `ehshow` | ehshow ADDR..: bytes of the function, exception tables, pieces, first text |
| `ehtry` | ehtry FILE..: every file = '// ADDR' line + variants separated by lines '====': rows and differences of each variant |
| `ehwhy` | ehwhy OUT: exception functions of a first-text run: why the text could not be written with objects, and the rows |
| `ehwhy1` | ehwhy1 ADDR ..: why the text of this function could not be written with objects (rcobj.WHY) |
| `fcscan` | fcscan [N] [SEED]: order compares of floats (comiss / comisd) in game functions by what reads the flags: jump, setcc, cmov; |
| `fdiff` | fdiff ADDR ..: rows of a known source's first list whose records differ from the printed text's list (statements equal): row, operand, field |
| `feat` | feat GAMEFILE EXTFILE [EXTFILE2 ..]: what the functions contain (loops, float code, exception tables, calls ..): share of the functions and exact share, the game next to the projects; |
| `fields` | fields ADDR ..: known functions, the first list of the true source against that of the text the printer makes of it: the raw words of every pair of records that differ, statement by statement (rcprint fields counts them over a sample). |
| `final1` | final1 ADDR OUT.cpp: the reader's first text of a function as the batch compiler sees it (raised, C++ linkage) |
| `first` | first N SEED OUT [MIN MAX]: the lifter's first text of N random functions of the game: rows, shape of the difference |
| `firstx` | firstx PROJECT\|all N SEED OUT [rec=0\|1\|both] [kinds=own,lib,gen] [MIN MAX]: first for the other projects (rcext): the lifter's first text of N random functions per project. |
| `flowitems` | flowitems ADDR: the flow of a known function's true first list as the printer sees it: as listed, with the parts of the loops taken back (breaks), with the tests joined; |
| `flowwhy` | flowwhy TEXTS.json [n=N] [skip=N] [budget=SEC] [show=N] [procs=N] [out=NAME] or flowwhy ADDR .. |
| `fltlit` | every scalar float operand of the game that lies in read-only data, by value. |
| `fltshare` | fltshare [RUN]: how many functions of a stored first-text run read a float constant that lies several times in the game, and how they do in the first text |
| `formtry` | formtry OUT @LIST\|SAMPLE ..: a change of the whole text, applied to every first text and compiled: differing lines before and after, for each form. |
| `fparent` | every function with C++ exception tables -> the cleanup pieces and catch pieces it owns; |
| `fpcount` | fpcount OUT[,OUT] : functions whose frame register differs between the game and the first text (rows of the prologue) |
| `fpmark` | fpmark [N]: functions with a true source and a float compare: does the pair (relation, jump) tell /fp:fast from /fp:precise? LoCmp 101860b0: precise = == / != with a parity jump; |
| `fpruns` | fpruns [out=DIR] [ADDR ..]: which part of the code comes from which command line -> data/flt_fpruns.json: [[start, end, key]], key = "fast" / "precise" / "?" + " GS" + " O1" + " Od"; |
| `fr2` | fr2 ADDR..: rows of the reader's first text |
| `fralcen` | fralcen RUN: over the functions of a stored first-text run (runs/low/RUN.json): objects of the local area by their offset (modulo 8, 16) and size, and the rows of the first text. |
| `fralign` | fralign SAMPLE..: frame objects whose alignment (SYM+0x30 = log2 + 1) differs between the true first list and that of the printed text (rcprint rt), functions with equal statements only: size, class, how the object is used on both sides, whether the code is eq |
| `frames` | frames OUT @LIST FOLDER (FOLDER "-": only the cells and the layouts the reader finds, nothing is compiled): what stands in the stack frame in front of StackPack::StackPacking 10091a70, of our text and of the known source: objects (in memory already in front of |
| `framewhy` | framewhy [FILE.json \| ADDR..] [n=N] [skip=K] [budget=6] [procs=P] [out=PATH]: measure FrameWhy on >900 B functions and verify every proposal with real cl.exe. |
| `frhome` | frhome RUN: over the functions of a stored first-text run: locals in home cells of the parameters (offset, size of the parameter whose home it is, size and accesses of the local), saved registers in homes, and the rows of the first text. |
| `frmiss` | frmiss RUN [OPT=VALUE ..]: the missed functions of a stored first-text run (runs/low/RUN.json) whose text puts a local at another place of the frame than the game: pairs of rows that differ in the displacement only, as places relative to the entry (homes >= 8, |
| `frobj` | frobj ADDR.. : the frame of a function as the lifter sees it: parameters (size, is one read as a plain operand on every way), objects and cells with their place (h0.. |
| `frord` | frord ADDR..: stores of a register into an own object and the memory operands through the same register, with their places in the game's code |
| `frparm` | frparm RUN: functions that store an incoming parameter register, still as it came in, into the local area. |
| `frspill` | frspill RUN: plain cells of the frame (no object for the lifter) in functions that leave callee-saved registers unused. |
| `frsyms` | frsyms ADDR\|FILE.cpp [all] [point=NAME:enter] [NAME ..]: the variables of a first list (of a known source or of the functions of a probe file; |
| `frthru` | frthru RUN [N]: `obj.f = E; .. E ..` in the first text of the functions of a stored run: rows with every later E up to the next call read as obj.f, against the text as it is. |
| `frx16` | frx16 RUN: 16-byte moves between memory and the frame through xmm0..5 by where the value comes from, exact and missed. |
| `ft` | ft ADDR[+].. the reader's first text (all lines, compact) and, with +, the rows that differ side by side |
| `funforms` | funforms [N=24]: the cleanup / catch pieces that are functions of the index, grouped by their instruction form (operands blanked) |
| `fvars` | fvars [out=DIR]: read-only float places the code reads that are objects of the source, not literals: no `__real@` / `__xmm@` public covers them (`datasym`) -> data/flt_fvars.json {addr: [name, base, size]}; |
| `game` | no description |
| `goal` | goal ADDR.. FILE.jsonl ..: the optimizer's result list (GlobalOptimize:leave) of the true source against that of the reader's best text, canonical names, as a diff: what the reader's text says differently, free of spelling |
| `gotos` | gotos OUT LISTFILE: every `goto` of the first texts on its own: the code behind its label copied to it (rcways.dup, the inverse of FgDoCommonTailMerge 100b4e10 and FgTryTailMerge 100b6d60), compiled and compared; |
| `grp` | grp OUT SECS OLDTAG[,OLDTAG] ADDR..: run the reader on a list of functions (@FILE: a list in runs/low) and compare with stored runs |
| `headcen` | headcen ADDR..: what FgDoHeadMerge 101a8480 moves when the TRUE source is compiled: the instructions of the range, in front of the compare or between compare and jump |
| `heavy` | heavy.turn(): waits until no other heavy run is going on; |
| `hidden` | hidden OUT @LIST FOLDER [SECONDS]: the texts of a folder (ADDR.cpp) through level 2 (rchidden.best); |
| `hk` | hk FILE.cpp\|0xADDR FUNCTION\|- ROUTINE\|0xVA[,ROUTINE..] [EXPR ..] [f=FLAG,FLAG]: every call of the compiler's routines while FUNCTION is compiled: the values of the expressions at the entry and eax at the way out (al for a byte). |
| `homeof` | homeof FILE.cpp [FLAG ..]: where each function's locals lie, as home cell numbers (0 = first parameter's), from the compiler's listing |
| `homepar` | homepar FIRST.json [show=N]: functions of a first-text run in which a register parameter is stored in its own home cell in front of the prologue and only read back from there although callee-saved registers are free. |
| `homeplace` | homeplace OUT @LIST FOLDER: TEST SET. The step "a frame variable is read from its place" (rcalt.homed; |
| `inlinewhy` | inlinewhy TEXTS.json [n=N] [skip=N] [all=1] [budget=SEC] [show=N] [out=NAME] or inlinewhy ADDR .. |
| `joint` | joint FILE.jsonl OUT [n=N] [rounds=R] [each=TEXTS]: texts the search got stuck on. |
| `judged` | judged OUT @LIST FOLDER: the taught allocator (ColorWhy.taught) asked about every text of a folder: wrong decisions with their reasons, or why there is no answer. |
| `keepwall` | keepwall TEXTS.json: exact texts that hold `v = v ? v : v;` (rcread.keep). |
| `kindex` | kindex KIND [N]: solved functions whose last chain uses KIND, shortest chains first |
| `kindtest` | kindtest FILE.jsonl[,FILE] KIND[,KIND] [MIN MAX] : on the best text of every function the reader missed, each alternative of these kinds alone: how often it is offered, brings fewer rows, solves the function. |
| `kindtry` | kindtry OUT KIND @LIST FOLDER: every step of one kind applied alone to the text of a folder and compiled: differing lines before and after. |
| `latecen` | latecen @LIST.json\|ADDR.. [out=NAME]: which flow routines of the compiler change something in the target function when its TRUE source is compiled (routine: calls that returned non-zero). |
| `layouts` | layouts OUT @LIST N [SECONDS]: N 0: the first text against the best over all open points of the lifter (rcread.lifted); |
| `leafw` | leafw FILE.cpp [NAME]: every operand record of the first list of a probe with its flag words (+0xc, +0x18, +0x1c, +0x3c) and the flag words of new symbols (+8, +0x30, +0x44) |
| `left` | left OUT SECS ADDR..: run the reader on functions and print the bodies and differing rows of those that stay inexact |
| `leftover` | leftover FILE.jsonl [min=SIZE] [max=SIZE] [out=NAME]: what is left of a function after the search, sorted by the pass that decides it. |
| `leftrows` | leftrows RESULTS.jsonl [max=6]: for every function the whole search left with 1 to max differing rows (results of `oneall`) the rows of its best text: kind \| original \| ours |
| `levels` | levels PROJECT[,PROJECT ..] N SEED OUT MIN MAX [kinds=own,lib]: how much of the way back works from each stage, on functions of the other projects (rcext; |
| `linked` | linked FOLDER\|@LIST OUT [JOBS]: compile every text FOLDER/0xADDR.cpp (with a list: the first text, written to runs/low/tx_OUT) of a program function and put its object at an address of its own: sections with all relocations filled in, symbols of the program at |
| `listfacts` | listfacts FILE.json KEY,KEY.. [n=N] [skip=N] [show=N] [out=NAME] [depth=N]: functions whose first text gives nearly the right bytes (FILE: key -> [[rows, size, address], ..]): which facts of the list in front of the register allocator explain the difference (m |
| `listgap` | listgap OUT @LIST FOLDER: TEST SET, ranking only. |
| `listrt` | listrt FILE.cpp [text] [NAME ..]: round trip of a probe file through the printer: the compiler's first list of each function is printed as a text, that text is compiled again, the two lists are compared (rcprint.Canon). |
| `lists` | lists FILE.cpp [flags=..]: the list in front of the optimizer and the optimized list of every function of a source file. |
| `locktest` | locktest @LIST.json\|ADDR.. [old]: first text -> named pointers (rcsched.locks) as long as they help: rows before and after. |
| `look` | look FILE.cpp [name=FUNCTION] [in=ROUTINE] [flags=/O2,..] [max=60] ADDRESS[:WHAT[,WHAT]] ..: what the compiler holds in its registers each time it comes by an address inside one of its routines, for one function of the file and, with in=, only while that routi |
| `lookt` | lookt ADDR..: game instructions, the first text, and our instructions, short |
| `loops` | loops N SEED: random functions with counted loops: first text as it is / every counted loop with its index back / the same, start addresses first; |
| `loopwhy` | loopwhy @LIST FOLDER: every do loop of the texts of a folder given to the inverse of the loop phase (rcloop.natural) once more: how many turn back, and the reason of each that stays, with examples. |
| `lostargs` | lostargs OUT @LIST: census from the bytes alone. |
| `lowall` | lowall OUT OLDTAG[,OLDTAG]: best straight rows (all lifter axes, no search) of every pool function -> comparison |
| `lowcen` | lowcen OUT [show=FEATURE]: what the machine code of a sample of `first` contains (jump tables, subtract chains, vector instructions, setcc / cmov / sbb ..) and how many of these functions the first text reproduces: ranks the branches of the lowering routines b |
| `lowcmp` | lowcmp OUT OLD\|- [SAMPLE..]: best straight rows (all lifter axes, no search) -> compared with an earlier run (runs/low/OLD.json) |
| `lphase` | lphase OUT @first2:MIN:MAX:N \| ADDR..: what the loop phase does to the reader's first text (the printed list should be left alone by it): per function the Lopt routines that change the list, with the lines they take away and put in |
| `markcen` | markcen SAMPLE..: known functions, true first lists against the stored lists of the printed texts (RC_RUNS): how often an add with a constant is marked as member access (+0xf = 0x1e, RdrOpField 100b86e0) or a multiplication as index (0x1f, RdrOpIndex 10176030) |
| `marks` | marks OUT @LIST: known functions, their true sources: which marks (tuples of kind 0x14 other than 0x577, and 0x548) are still in the list when CleanSsa 1007c5b0 begins, and on which source line. |
| `mention` | mention FILE.jsonl OUT.jsonl [MAX]: experiment with the numbers of variables (order of first mention, SymNew order of the front end; |
| `missclass` | missclass FILE: what the missed first texts miss: only registers, only order, or structure (instructions missing / extra), by size |
| `modflags` | modflags [out=DIR]: the compiler's command line of every object file of the game (LF_BUILDINFO, S_BUILDINFO 0x114c and S_COMPILE3 0x113c of its debug information) -> data/flt_mods.json, one entry per object file (out: another folder than data) |
| `modlist` | writes docs/MODULES.md, one line per module and script, from the first sentence of the summary of each class in src/rc and src/scripts |
| `mutlook` | mutlook FILE.jsonl ADDR: every single step of rcmut on the text of a result, and whether the alternatives of the changed text and its raising come to an end |
| `names` | names [DIR ..]: jobs for worker processes (`Pool.map("module.function", ..)`) whose name leads to no function: the compiler finds every other name that is used but not defined, these are looked up only when the program runs (src and the copies in agents; |
| `nan3` | nan3 FILE.cpp: the float compares of a probe file under /fp:precise and /fp:fast side by side |
| `narrowand` | narrowand OUT[,OUT] : functions of stored first-text runs where the game keeps a 4-byte load / and and the text gives a byte-size one (or the other way round), with the rows left |
| `near` | near TAG MAXROWS [MINROWS] [ADDR..]: the differing rows of the best texts that are close, one block per function |
| `nearlist` | nearlist N TAG[,TAG]: the functions of stored runs whose best text differs in at most N rows |
| `nearmiss` | nearmiss FILE.jsonl OUT.json [MAX]: the differing machine rows of every stored best text with at most MAX (8) of them: {address: [[tag, [original rows], [our rows]], ..]} |
| `needed` | needed OUT PROJECT:ADDR\|PROJECT@FILE\|PROJECT@FILE.jsonl ..: which decisions of a function's source the bytes depend on and the reader gets wrong. |
| `numbering` | numbering FILE.jsonl [COUNT ..]: exact texts with that many unused variables in front of the others. |
| `numbers` | numbers OUT @LIST [n=N] [FOLDER]: how much hangs on the numbers of the variables alone. |
| `objwhy` | objwhy ADDR .. or objwhy OUT N: which variables of the first text are class objects, asked from the register allocator backwards (ColorWhy.objects) with the registers of all instructions that match the machine code; |
| `oneall` | oneall LIST.json OUT SECS [PROCS]: the whole reader on a list of addresses, results to runs/low/OUT.jsonl |
| `onestep` | onestep NAME OUT [kinds=part,keep,..] [max=ROWS] [n=N] [each=TEXTS] [seed=S]: the misses of a sample (runs/low/NAME.json, made by `first`): every single step of the search is applied alone to the first text, no search. |
| `onlyin` | onlyin OUT [N]: machine opcodes that stand only in the game's rows or only in ours, by number of first texts (runs/low/OUT.json) |
| `optcmp` | optcmp OPT=VALUE[,OPT=VALUE..] ADDR..\|@LIST.json\|N SEED [MIN MAX] [text=1]: the first text with these options against the default: rows of both, for the functions whose text changes. |
| `optlist` | optlist FILE.json[:KEY] OPT,OPT.. [out=NAME] [all]: opttest over the addresses of a file under runs/low (a list, or the list KEY of an object; |
| `optsites` | optsites ADDR,ADDR..\|SAMPLE OUT: the lifter's options (rclow.axes) hold for a whole function. |
| `opttest` | opttest N SEED OPT,OPT.. [out=NAME] [lo=BYTES] [hi=BYTES]: random functions whose first text a rule (switched off with OPT=0; |
| `opttext` | opttext ADDR opt=value .. : the lines of the first text that change when one option of the lifter changes |
| `oracle` | oracle LIST.json OUT [SECS [PROCS]]: the search of the reader on known functions, guided by the true list in front of the register allocator (rcoracle). |
| `ordertry` | ordertry OUT @LIST FOLDER [show]: the scheduler (Schedule 100bf7e0) asked backwards for every text of a folder (ADDR.cpp): what stays open per stretch, which of its answers could be written into the text and how many rows each of them leaves. |
| `orphan` | orphan N SEED: jumps nothing leads to (behind a return or a jump, no jump goes there), and what goes to the same target. |
| `outside` | outside ADDR.. : the frame offset a refusal 'frame address outside every object' is about, the objects next to it and the instructions that touch its neighbourhood |
| `pairlists` | pairlists FILE.jsonl OUT [n=N] [at=VA,VA..]: the text the reader started from and the exact text it reached (results of `shrink`): the compiler's list at the given routines (default: end of the optimizer = begin of the lowering, and in front of the register al |
| `passdiff` | passdiff SAMPLE.. \| 0xADDR.. [out=NAME] [pass=NAME,NAME] [show=1]: which passes change the instruction list, and in how many functions. |
| `passmap` | passmap SAMPLE.. \| @LIST.json out=NAME: where in the compiler every routine runs: a one-shot breakpoint at every routine of local/c2decomp/functions.tsv, and at its first call the chain of callers (the frames linked through ebp). |
| `passtext` | passtext ADDR [pass=NAME,NAME] [find=REGEX] [with=FILE: the function's own text] [dump=FILE: write the whole text and stop] [< replacements]: which passes change the instruction list of a TEXT (the lifter's first text of a function, with 'old ==> new' lines ap |
| `passwhy` | passwhy OUT SPECS.json @LIST FOLDER [MAX]: which routine of the compiler makes the wrong places of our texts. |
| `path` | path FILE.cpp ROUTINE [name=FUNCTION] [op=52c] [full=1] [max=20]: the way the real compiler takes through one of its routines, call by call: the tuple handed over in ecx (opcode, kinds of the sources), then the jumps with their condition, `+` taken, `-` not ta |
| `place` | place OUT @LIST SECONDS [FOLDER] [more=SECONDS for level 2]: the first texts (or the ones of FOLDER, ADDR.cpp) through level 1, place by place (rcplace); |
| `placedeep` | placedeep NAME.jsonl OUT [n=N] [places=K] [beam=B] [each=TEXTS] [depth=D] [seed=S]: is a wrong place without a repair missing a form, or does it need several steps together? For the texts the full search ended with (runs/low/NAME.jsonl): up to K places per fun |
| `placekinds` | placekinds OUT @LIST FOLDER: the texts of FOLDER (ADDR.cpp) against the machine code: every place that was decided in front of the allocator and differs, with what the bytes show there (rcrun.kinds). |
| `places` | places NAME OUT [n=N] [each=TEXTS] [seed=S] [min=ROWS] [max=ROWS]: for misses of a sample (runs/low/NAME.json) every single step of the search is applied alone to the first text, and judged at every wrong place of its own (a stretch of differing rows), not by  |
| `plainname` | plainname FILE.jsonl: exact texts whose log keeps an ADDRESS in a variable: rows without the `v = v ? v : v;` line |
| `pr` | pr FILE.cpp [f=FLAG,FLAG] [NAME ..]: compact code of the functions of a probe file |
| `predump` | predump ADDR [VA]: the raw operands of the list at a routine (default: in front of NColor) in the compile of the first text |
| `prelist` | prelist FILE.cpp NAME..: the list in front of the register allocator for functions of a source file. |
| `prl` | prl FILE.cpp [f=FLAG,FLAG] [NAME ..]: the whole code of the functions of a probe file, one line per function |
| `ran` | ran SAMPLE.. \| @LIST.json out=NAME: which routines of the back end run when the known sources are compiled (a one-shot breakpoint at every routine of local/c2decomp/functions.tsv): runs/low/NAME.json, routine address -> number of sources it ran for. |
| `rawdiff` | rawdiff SAMPLE.. [show=ADDR]: known functions printed from their true first list (`rcprint rt` ran before): the raw instructions of both first lists, not the statements. |
| `rbconst` | for the output lines of rbtest (stdin): does a constant reach the shared `movzx eax, r8` on one of the ways into it? |
| `rbtest` | rbtest OUT : functions of a stored run whose result is handed over as `movzx eax, r8`: rows with and without the byte result, next to how the return is reached (ways into it, instructions behind the movzx, constants among the values) |
| `reach` | reach OUT @LIST [KIND ..]: writes the first texts of a list to runs/low/tx_OUT without compiling them, and counts in how many functions a kind of step of the search is offered. |
| `readown` | readown FILE.cpp [NAME ..] [whole=SECS] [show=1] [out=NAME] [k=v ..]: the reader on own probes. |
| `redo` | redo OUT PATTERN\|@LIST.json [max=60]: first texts again (present code) for the functions of a stored first-text run (runs/low/OUT.json) whose differing rows match a regular expression on the game's side or ours (or: that are on a list); |
| `regcen` | regcen @LIST.json\|ADDR.. [out=NAME] [point=NColor:enter] [n=N]: the reader's best first text against the true source at the entry of the register allocator: what differs in the instruction list (order, an extra copy, another form), or nothing (then symbol numb |
| `regwhy` | regwhy OUT [n=N] [out=NAME] : the functions of a stored run that miss only in registers, by the reason of the first register decision of the compiler that goes another way (rcreg.reason) |
| `rejump` | rejump N SEED: conditional jumps whose target begins with the very compare they have just used. |
| `reloads` | reloads NAME 0xADDR.. \| @FILE: known functions in which PpSsaIndirLoad 10073630 turns the second read of a place into a copy of the register that holds it already (`mov r2,[P]` -> `mov r2,r1`): the traces of a place that is read twice in the source although no |
| `repertoire` | repertoire OUT @LIST FOLDER [SECONDS]: TEST SET, measurement only. |
| `resrows` | resrows RESULT.jsonl [max=ROWS] [ADDR ..]: the texts of a result file (runs/low, one line per function with "addr", "size", "text") compiled again, each with its differing rows |
| `restv` | restv ADDR.. [-t] [-q]: whole reader, the best text's differing rows and the text lines (statements only) |
| `retkind` | retkind OUT @LIST: known functions: does the source return a value (from the decorated name), and does the first text? Says how often the reader's decision (Lift.leftover) is right |
| `rownorm` | the shape of one instruction row: registers by size, numbers as N, stack places as [S], memory as [M] (clus, classlist, missclass) |
| `rowsof` | rowsof FILE.jsonl ADDR [ctx]: the stored best text of a function against the game: every row, ours beside where it differs |
| `sbbcen` | sbbcen OUT ..: every `sbb r,r` of the samples OUT with what sets its carry and what is done to r right behind it, counted per form of QuesTrySBBPattern 10045180 |
| `schedhead` | schedhead ADDR FOLDER [FROM] [N]: N instructions in front of Schedule 100bf7e0, ours (FOLDER/ADDR.cpp) and the known source's, with what the scheduler sees of their operands: symbol, class, flags, alias set. |
| `schedwhy` | schedwhy @LIST \| FILE.json KEY,KEY.. (SW_FROM=FOLDER: the texts of a folder in place of the first texts) [n=N] [show=N] [out=NAME]: functions whose first text gives the right instructions in another order (FILE: key -> [[rows, size, address], ..]). |
| `second` | second OUT @LIST FOLDER: reach of the steps of rcplace.second (a value that has several registers in the program becomes several variables) over a list of texts: in how many functions there is such a step, in how many one of them makes the taught allocator bet |
| `selfrt` | selfrt N SEED NAME [MIN MAX] \| selfrt truth NAME SAMPLE.. |
| `shape` | shape FILE.cpp [flags]: the address shape GetShapeAndOffset 10055b00 writes for every memory access MapPointsAtSets 100541f0 numbers, with the access' set number |
| `show1` | show1 ADDR [k=v ..]: first text of the lifter, compiled, with the differing rows; |
| `shrink` | shrink OUT NAME..: functions the whole reader made exact and the first text did not (results runs/low/NAME.jsonl). |
| `signt` | signt ADDR..: rows of the first text with the sign of single variables changed (alternative `sign` of rcalt) |
| `silent` | silent OUT @LIST FOLDER HT.json: TEST SET, measurement only. |
| `skel` | skel ADDR.. [now [OPTION=VALUE ..]]: flow skeletons of the compiler's own list text (T) and the lifted text (L) |
| `skelctx` | skelctx ADDR PATTERN [N]: the first text of a function, the first N (3) differing regions in which a pattern (regular expression over "mn ops") occurs on either side, both sides next to each other |
| `smallrest` | smallrest FILE.jsonl[,FILE] MAXROWS [MIN MAX] [skip=ADDR,..] [only=ADDR,..] : the differing rows of every nearly exact function, compactly (no lock, one process) |
| `srctest` | srctest N SEED: how many functions of each project have a source text, by kind |
| `stagel` | stagel FILE.cpp NAME POINT [POINT ..]: the instruction list of one function of a probe at routines of the compiler (POINT = `Routine:enter` or `Routine:leave`) |
| `startax` | startax N SEED: for every axis whose first value is not the lifter's own default: the first text with it and without it (random functions 24-900 B, no search), exact counts by axis and value; |
| `startone` | startone ADDR [SECONDS] [OUT.cpp]: the first text of one function, with the time of its three parts (lifting, axes, printing); |
| `stepfail` | stepfail OUT @LIST FOLDER: every step the search can take from the texts of a folder (ADDR.cpp), carried out once without compiling: how often each kind gives a new text, nothing, or stops with an error. |
| `stretchends` | stretchends SAMPLE.. [show=N]: what ends the stretches of the scheduler (Schedule 100bf7e0) in the known functions: the tuple the next one begins with or this one ends with, and which marks stand in the list at that time |
| `structwhy` | structwhy TEXTS.json [n=N] [skip=N] [budget=SEC] [show=N] [procs=N] [out=NAME] or structwhy ADDR .. |
| `stuck` | stuck OUT @LIST FOLDER: why the search over places (rcplace.solve) stops. |
| `sub` | sub TAG ADDR: reads variants from stdin: blocks 'NAME' / lines 'old ==> new' (regex off), separated by empty lines; |
| `subb` | subb TAGS ADDR [diff] < variants (block = name line + lines `old ==> new` (\n = line break), empty line between): on the best stored text of the runs |
| `subl` | subl ADDR [diff] [k=v ..] < variants: replacements in the lifter's first text; |
| `symal` | symal FILE.cpp [NAME ..]: the variables of each function's first list with class, size and alignment (symbol +0x30: log2 + 1) |
| `symborn` | symborn FILE.cpp [NAME ..]: which routine makes the symbols of the frame objects of a probe and which alignment it hands on: the records of the front end (SSR) at the return of getsym 10123ee0 and newnametabwithname 10122d40, at SymPromoteTmpvar 1008f830 and S |
| `symord` | symord ADDR.. \| SAMPLE..: for known functions whose printed first list agrees with the true one: the symbols in the order of their numbers in the true list, with the number the printed text gives them (runs/il0rt). |
| `symwords` | symwords ADDR [CLASS]: known function: the raw words of the symbols (class 4 = locals) of the true first list and of the printed text's, side by side symwords FILE.cpp [CLASS]: the same for every function of a probe |
| `tailmark` | tailmark N SEED [SHOW]: how often `test r, r` stands directly behind an instruction that has set the flags for r already, by the kind of the block. |
| `tdiff` | tdiff ADDR k=v ..: the lifter's first text with and without an option (unified diff) and the rows of both |
| `texts` | texts NAME ..: the first text of every function in runs/low/NAME.json (result of `first`), saved as runs/low/claude/txt_NAME.json {address: [size, rows, text]}; |
| `trips` | trips OUT NAME LIST.tsv [K] [E]: the round trip of the probe files, asked for decisions. |
| `truth` | truth ADDR..: the function itself (last part) of a true source that compiles to the game's bytes |
| `truthtest` | truthtest PER SEED [PROJECT ..]: rcext.truth on PER random functions with own source per project |
| `trytext` | trytext ADDR FILE.cpp ..: compile hand-written variants of a known function (`rt_fn`) and compare each with the compiler's true first list and code. |
| `turns` | turns OUT @LIST FOLDER [steps]: the values the loops of our code and of the program step (rcrun.turning), text by text: in how many functions they are the same, and what differs. |
| `unnamed` | unnamed OUT PROJECT:ADDR\|PROJECT@FILE ..: which local variables of the known sources have a name when the optimizer starts (GlobalOptimize 1009c270), and what else is to be seen of them there. |
| `unrolled` | unrolled ADDR\|@FILE ..: loops the compiler unrolled or vectorized (LurUnroll 100866b0, Vectorize 101637f0) as the reader sees them in the bytes: how many it takes back to one loop, and why it leaves the others (rcfn.Fn.unroll) |
| `unsched` | unsched SAMPLE\|ADDR.. out=NAME: for known functions every stretch the scheduler works on, the order in front of Schedule 100bf7e0 and behind it, with the edges of DagBuildGraph 100e29e0 that the finished order gives. |
| `unsup` | unsup N MIN MAX SEED: random game functions of a size range -> text or the reason why there is none (no compile) |
| `vartest` | variadic scan (rcsig.variadic) against the debug records: the game (functions with a record) and the projects (all) |
| `vbforms` | vbforms [N]: constructors of classes with virtual bases in the image (a clean-up piece that destroys at `this + N` when a bit of the "most derived" flag is set): per function the kinds of its states and where the bases stand; |
| `vocab` | vocab ADDR.. \| @LIST.json from=FILE.jsonl [out=NAME] [rounds=10] [procs=1] Is the true form already in the reader's vocabulary? The reader's alternatives are applied to its best text, judged NOT by the bytes but by the distance of the optimizer's result list t |
| `vocclass` | vocclass NAME.jsonl [show=CLASS] [max=N]: the lines vocab left over, sorted into kinds; |
| `vocsum` | vocsum FILE.jsonl [N]: the lines the vocabulary test could not make, by form: number of functions, lines, examples |
| `vtext` | vtext ADDR FILE.jsonl: the text the vocabulary test ends with, its rows, and the flat text printed from the true list with its rows |
| `whatif` | whatif ADDR .. [skip=N]: known functions whose first list is printed back as C++: the list of the true source and that of the printed text stand behind the inliner side by side (GlobalOptimize 1009c270). |
| `whereop` | whereop OP ADDR.. : statements of the lifted form that still hold a node of this kind, with the instruction they come from |
| `whichopt` | whichopt ADDR..: which option of the lifter (value 0) changes the first text, and the rows with it; |
| `whots` | whots ADDR K : which step of the lifter changes the argument types of the call at instruction K. |
| `whynone` | whynone OUT[,OUT] : functions of stored first-text runs without a text: message, module and routine the refusal comes from (present code) |
| `xcensus` | xcensus OUT MAXROWS MAXN SEED EXTFILE ..: the misses of 1..MAXROWS rows (or, MAXROWS negative, all others) of EXTFILE: statements of the first list, true source against first text, per function -> runs/low/OUT.json [[project:addr, size, rows, [[true ..], [ours |
| `xmiss` | xmiss PROJECT ADDR [opt] [rec=0]: a miss of the reader next to the truth: source, first text, differing rows, and the statements of the first list (opt: the optimized list) where the true source and the first text differ |
