# The map of the compiler

Every routine of the back end (c2.dll 17.00.61030) that runs when 417 known sources are compiled, in the compiler's own order. Written by `bin/rc ccmap` from the recording of `bin/rc passmap` (at the first call of a
routine the chain of its callers) and from `status.tsv`, which is kept by hand. A routine called from several passes stands where it is called first most often. `routines.tsv` has one line per routine.

Status: **proved** = read completely and rebuilt as a program (`src/model/`) that gives the compiler's own instruction list for all test functions (`bin/rc prove`); **checked** = read from the first to the last line, every branch written down in the chapter, and checked against the code by a second reader; **read** = the same without the second reader; **none** = no effect on
the code (tables, files, messages, memory); **named** = an older note names it, which says nothing about how much of it was read; **-** = nobody has looked at it.

| Chapter | Routines | Bytes | proved | checked | read | none | named | - | understood, by bytes |
|---|---|---|---|---|---|---|---|---|---|
| 01 Start-up, switches, tables, the files of the front end | 1606 | 365545 | 5 | 0 | 0 | 1206 | 25 | 370 | 72 % |
| 02 The reader: from the expression stream to the first list | 210 | 106127 | 65 | 0 | 120 | 24 | 0 | 1 | 96 % |
| 03 Setting a function up: returned objects, exceptions, buffer checks, warnings | 176 | 59708 | 26 | 0 | 150 | 0 | 0 | 0 | 100 % |
| 04 Inline expansion | 132 | 46090 | 47 | 0 | 61 | 24 | 0 | 0 | 100 % |
| 05 Who may touch what: alias sets and definitions | 219 | 82499 | 108 | 0 | 102 | 9 | 0 | 0 | 100 % |
| 06 Flow graph and block order | 152 | 29828 | 105 | 0 | 2 | 0 | 4 | 41 | 82 % |
| 07 Global optimizer, first part: constants, copies, dead stores | 110 | 49467 | 76 | 0 | 13 | 21 | 0 | 0 | 100 % |
| 08 Global optimizer on SSA form | 88 | 33659 | 59 | 0 | 29 | 0 | 0 | 0 | 100 % |
| 09 Vectorizer and dependence tests | 307 | 107345 | 178 | 0 | 129 | 0 | 0 | 0 | 100 % |
| 10 Global optimizer, second part: common expressions, assertions, blocks | 170 | 80888 | 124 | 0 | 43 | 3 | 0 | 0 | 100 % |
| 11 Loops: counts, strength reduction, unrolling | 311 | 81389 | 252 | 0 | 59 | 0 | 0 | 0 | 100 % |
| 12 Behind the optimizer: updates in place, addresses, questions, products | 96 | 26713 | 71 | 0 | 13 | 10 | 0 | 2 | 99 % |
| 13 Lowering to machine operations | 209 | 79182 | 35 | 0 | 150 | 24 | 0 | 0 | 100 % |
| 14 Between lowering and the registers: peepholes, early tails | 55 | 15550 | 20 | 0 | 34 | 1 | 0 | 0 | 100 % |
| 15 Which values become register candidates | 81 | 31944 | 5 | 0 | 76 | 0 | 0 | 0 | 100 % |
| 16 The register allocator | 249 | 88807 | 163 | 0 | 86 | 0 | 0 | 0 | 100 % |
| 17 Flow behind the registers: tails, exits, jumps | 83 | 24226 | 29 | 0 | 54 | 0 | 0 | 0 | 100 % |
| 18 The stack frame, prologue and epilogue | 97 | 39847 | 57 | 0 | 10 | 0 | 3 | 27 | 91 % |
| 19 Late peepholes on SSA form | 212 | 109723 | 123 | 6 | 79 | 4 | 0 | 0 | 100 % |
| 20 Cleaning up and the scheduler | 106 | 37279 | 32 | 0 | 74 | 0 | 0 | 0 | 100 % |
| 21 Encoding | 240 | 57109 | 80 | 0 | 4 | 0 | 14 | 142 | 58 % |
| 22 Object file, unwind data, debug data | 256 | 43604 | 15 | 0 | 1 | 0 | 9 | 231 | 12 % |
| 02 to 21, the part that makes the code | 3303 | 1187380 | 1655 | 6 | 1288 | 120 | 21 | 213 | 96.9 % |
| all | 5165 | 1596529 | 1675 | 6 | 1289 | 1326 | 55 | 814 | 89 % |

## 01 Start-up, switches, tables, the files of the front end

- **entry**: 27 routines, 2140 bytes; largest `__CRT_INIT@12` 501, `___isa_available_init` 313, `__DllMainCRTStartup` 268, `__IsNonwritableInCurrentImage` 164, `___security_init_cookie` 154, `__onexit` 153
- **DoStartupInits**: 1211 routines, 296380 bytes; largest ``dynamic_initializer_for_'Intrin_attrs''` 151105, ``dynamic_initializer_for_'RegSymShared''` 65025, `cgintrin_data_init::cgintrin_data_init` 32553, ``dynamic_initializer_for_'Diff_arg_intrinsics''` 31069, `VectorOpcodeTableMD::VectorOpcodeTableMD` 872, `tagMOD::tagMOD` 415
- **MainInit**: 24 routines, 6018 bytes; largest `MscProcessSwitches` 2315, `substr` 475, `MscFltInit` 383, `getmem` 382, `build_predef` 360, `unconcat` 294
- **InitializeMainThread**: 6 routines, 1826 bytes; largest `InitContextMembers` 1392, `ResetContext` 219, `MEMALLO::RegisterAllocator` 65, `create_locks` 63, `AllocateContext` 46, `InitNoResetContextMembers` 41
- **build_predef**: 20 routines, 2745 bytes; largest `SsrMapSectionAttributes` 314, `build_septext_segm` 257, `seginit` 244, `build_deadtext_segm` 244, `SSSetKey` 242, `symadd` 229
- **read_gloil_header**: 7 routines, 10650 bytes; largest `readsym` 8897, `read_gloil_header` 1437, `zswread` 121, `loread` 74, `shread` 56, `__alloca_probe` 43
- **read_globsym**: 46 routines, 11367 bytes; largest `getsym` 2622, `SsrSegmap` 1675, `new_assocseg` 1203, `putsym` 454, `symnames` 378, `MdmDataAlignment` 349
- **read_initil**: 9 routines, 2771 bytes; largest `init_values` 1158, `process_initil` 746, `SsrAddInitializerSyms` 190, `symlookglobal` 167, `read_initil` 136, `SsrFindInitializerSeg` 127
- **dop2**: 80 routines, 11457 bytes; largest `NColMdInitialize` 1321, `dop2` 852, `GenerateCodeGenSummary` 720, `InlInitWvm` 658, `CgBuildCallGraph` 638, `symlook` 598
- **EncInit**: 126 routines, 16493 bytes; largest `obj_start` 967, `CoffOpenSection` 764, `MscAllocateSegments` 744, `CoffInit` 740, `coff_start` 677, `DebugInfoClasses::V7DebugSSectionWriter::AddSubsection` 595
- **MainEnd**: 50 routines, 3698 bytes; largest `LiModuleEnd` 368, `std::_Tree<std::_Tmap_traits<tagMOD*,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>,std::less<tagMOD*>,UTCPoolAllocator<8,std::pair<tagMOD*,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>_>_>,0>_>::_Insert_at<std::pair<tagMOD*_const,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>_>&,std::_Tree_node<std::pair<tagMOD*_const,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>_>,void*>*>` 289, `std::_Tree<std::_Tset_traits<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>,0>_>::_Insert_at<LISTER_BUFFER*,std::_Nil>` 286, `std::_Tree<std::_Tmap_traits<tagMOD*,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>,std::less<tagMOD*>,UTCPoolAllocator<8,std::pair<tagMOD*,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>_>_>,0>_>::_Insert_nohint<std::pair<tagMOD*_const,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>_>&,std::_Tree_node<std::pair<tagMOD*_const,std::set<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>_>_>,void*>*>` 182, `std::_Tree<std::_Tset_traits<LISTER_BUFFER*,LISTER_BUFFER::ListBufferSorter,UTCPoolAllocator<8,LISTER_BUFFER*>,0>_>::_Insert_nohint<LISTER_BUFFER*,std::_Nil>` 181, `MainEnd` 165

## 02 The reader: from the expression stream to the first list

- **RdrReadProc**: 1 routines, 2808 bytes; largest `RdrReadProc` 2808
- **getsym**: 4 routines, 1125 bytes; largest `datalloc` 854, `InlMightInlineEntry` 157, `GSMakeArrayPad` 68, `MdmSizeBasedAlignment` 46
- **RdrGetTuples**: 36 routines, 19605 bytes; largest `getattrib` 4027, `RdrGetTuples` 2221, `RdrPragma` 1649, `SymFindEquiv` 1197, `read_pragma_info` 1008, `SymMakeEquiv` 978
- **FUN_1012ab80**: 27 routines, 15189 bytes; largest `RdrBinaryOp` 2980, `FUN_1012ab80` 2025, `RdrAssign` 1684, `Tuple::Free` 1306, `SymMakeUserVar` 1165, `RdrBitAssign` 829
- **FUN_1012a490**: 47 routines, 28103 bytes; largest `RdrFunction` 5457, `MscProcessIntrinsic` 5167, `ILReader::RdrReadNextILExpression` 1638, `Tuple::Alloc` 1562, `RdrArgument` 1194, `MscCxxIntrin` 1020
- **FUN_1012b5c0**: 62 routines, 25424 bytes; largest `FUN_1012b5c0` 5233, `RdrOpThunkX` 2534, `RdrQuestionOp` 1859, `QuesTrySBBPattern` 1700, `SwChooseMethod` 1063, `SwLinearSearch` 906
- **FUN_1012b370**: 3 routines, 1029 bytes; largest `FUN_1012b370` 578, `do_allotemp` 326, `Tuple::MakeUserAddr` 125
- **RdrFinalCleanup**: 9 routines, 7855 bytes; largest `RdrFinalCleanup` 4472, `MdmTransformArgs` 1130, `GoptFindCopyInitValue` 756, `TupleType::IsCompatibleWith` 569, `RdrAddVolatileAssignment` 334, `RdrConstMemcmpIntrinsic` 298
- **WpaGenConstGlobInfoUse**: 1 routines, 417 bytes; largest `WpaGenConstGlobInfoUse` 417
- **WpaGenConstParamInfoUse**: 2 routines, 1149 bytes; largest `WpaGenConstParamInfoUse` 1137, `WpaEntryConstParamInfo` 12
- **WpaGenRangeParamInfoUse**: 2 routines, 392 bytes; largest `WpaGenRangeParamInfoUse` 378, `WpaEntryRangeParamInfo` 14
- **RdrOpEq**: 5 routines, 1358 bytes; largest `RdrRegenTupVal` 498, `RdrOpEq` 344, `SduReplicateDeftree` 313, `cant_replicate` 170, `MdTmpregIsColored` 33
- **WpaMemorizeParamInfo**: 2 routines, 487 bytes; largest `WpaMemorizeParamInfo` 464, `WpaEntryRestrictParamInfo` 23
- **FUN_102b4b1d**: 1 routines, 374 bytes; largest `FUN_102b4b1d` 374

## 03 Setting a function up: returned objects, exceptions, buffer checks, warnings

- **dop2_GetInitialTuples**: 1 routines, 976 bytes; largest `dop2_GetInitialTuples` 976
- **MscRVOProcessFunc**: 4 routines, 1931 bytes; largest `MscRVOProcessFunc` 1094, `MscNewLeafForLVO` 400, `MscIsCopyConstructorForRVO` 295, `MscReplaceLeafsForLVO` 142
- **FgBuildFlowGraphMinimal**: 4 routines, 2812 bytes; largest `FgBuildBasicBlocks` 1320, `FgBuildFlowGraphMinimal` 749, `FgAddAllArcs` 716, `MEMALLO::FreePoolList` 27
- **FgFreeExistingGraph**: 1 routines, 895 bytes; largest `FgFreeExistingGraph` 895
- **dop2_InitialOptsAndSetup**: 1 routines, 2095 bytes; largest `dop2_InitialOptsAndSetup` 2095
- **RgnCreateRegionTree**: 2 routines, 1136 bytes; largest `RgnCreateRegionTree` 1015, `RgnMakeRegion` 121
- **WrnEmitWarnings**: 16 routines, 4288 bytes; largest `WrnMarkReturnBlocks` 1658, `WrnUnreachable` 828, `WrnInsertWarnPragmas` 508, `WrnReturn` 311, `WrnUninitSyms` 242, `WrnEmitWarnings` 215
- **GSOpt**: 10 routines, 4901 bytes; largest `GSOptAnalyzeFunc` 1422, `GSOpt` 1313, `GSOptCheckCallUseIsSafe` 855, `GSOptCheckUseIsSafe` 493, `GSOptCheckOffsetAndScale` 475, `GSOptCheckIntrinUseIsSafe` 185
- **WrnUninitSyms**: 11 routines, 5047 bytes; largest `PropagateSetsBackwards` 2233, `WrnUninitGenKill` 1508, `SbvCopy` 420, `WrnUninitGenKillSrcDataAddr` 364, `WrnUninitGenKillIntrinsic` 120, `EnumerateAutomatics` 119
- **MscFixGotoLinenumber**: 1 routines, 346 bytes; largest `MscFixGotoLinenumber` 346
- **FgSimpleFoldCmps**: 2 routines, 704 bytes; largest `FgSimpleFoldCmps` 675, `Tuple::HasBranchLabel` 29
- **GSShadowPtrParams**: 6 routines, 2373 bytes; largest `GSMakeProtectedCopy` 1210, `GSShadowPtrParams` 459, `GSReplaceVulnerableAppearances` 386, `GSMakeArrayPadIfNeeded` 163, `GSIsPtrParamCandidateFunction` 85, `LoRecordGSShadowFormalParams` 70
- **ItfRepairScopes**: 6 routines, 750 bytes; largest `ItfRepairOneScope` 554, `Tuple::MakePragma` 138, `Tuple::InsertBefore` 19, `Tuple::InsertAfter` 19, `FUN_1017a339` 18, `ItfBlockHasBeenClosed` 2
- **MdmFlagUnsafeForStackPackParams**: 2 routines, 301 bytes; largest `MdmFlagUnsafeForStackPackParams` 258, `FbvTestBit` 43
- **FgEliminateTailRecursionsInPredecessors**: 3 routines, 902 bytes; largest `FgEliminateTailRecursionInBlock` 541, `FgBlockHasOnlyFlow` 304, `FgEliminateTailRecursionsInPredecessors` 57
- **RefCounting::FillRefInstrs**: 2 routines, 391 bytes; largest `RefCounting::FillRefInstrs` 327, `RefCountingOpt::IsEnabled` 64
- **SymGarbageCollection**: 3 routines, 1307 bytes; largest `SymWalkTuples` 716, `SymGarbageCollection` 375, `SymWalkFunction` 216
- **EhStateNumbering**: 6 routines, 3665 bytes; largest `EhStateNumbering` 2736, `EhGenFunclet` 380, `EhMdGenFunclet` 346, `EhgUpdateEhState` 128, `EhInitEhCodegen` 62, `FUN_100aa34e` 13
- **RgnCleanupInitialEh**: 5 routines, 1715 bytes; largest `RgnCleanupTransfer` 604, `RgnCleanupInitialEh` 480, `RgnPropagateRegionInfo` 282, `RgnCleanupNewStates` 265, `RgnCxxEhOptConstraints` 84
- **preprocess_EH**: 1 routines, 533 bytes; largest `preprocess_EH` 533
- **CxxEH_canons**: 24 routines, 7833 bytes; largest `canon_OPPUSHSTATE` 2138, `canon_OPDTORACTION` 1818, `CxxEH_canons` 1239, `RgnMakeFuncletEntry` 346, `allocate_ehflag` 307, `SduHoistTuple` 266
- **postprocess_CxxEH**: 1 routines, 2220 bytes; largest `postprocess_CxxEH` 2220
- **FgCppDestructorMerge**: 31 routines, 3709 bytes; largest `FgCppDestructorMerge` 648, `MergePath` 585, `MatchDestructor` 332, `std::_Tree<std::_Tmap_traits<Tuple*,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>,DtorMapSorter,UTCPoolAllocator<8,std::pair<Tuple*,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>_>_>,0>_>::_Insert_at<std::pair<Tuple*_const,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>_>&,std::_Tree_node<std::pair<Tuple*_const,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>_>,void*>*>` 310, `CompareDestructors` 244, `std::_Tree<std::_Tmap_traits<Tuple*,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>,DtorMapSorter,UTCPoolAllocator<8,std::pair<Tuple*,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>_>_>,0>_>::_Insert_nohint<std::pair<Tuple*_const,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>_>&,std::_Tree_node<std::pair<Tuple*_const,std::vector<Tuple*,UTCPoolAllocator<8,Tuple*>_>_>,void*>*>` 206
- **EhSynchronousCleanup**: 9 routines, 3996 bytes; largest `EhSyncWalk` 1179, `NumOPDTORACTION` 936, `pop_mbargs` 548, `NumOPPUSHSTATE` 533, `analyze_dtorlist` 426, `NumOPPOPSTATE` 201
- **EhSyncWalk**: 3 routines, 1085 bytes; largest `SduRemoveTuple` 512, `EhFreeOPPUSHSTATE` 311, `EhSyncCleanDtor` 262
- **MscGlobalCtorPrePass**: 3 routines, 1866 bytes; largest `MscMergeFuncInterf` 1093, `MscGlobalCtorPrePass` 613, `SymbolEmission::FindInitializerSymbol` 160

## 04 Inline expansion

- **Inline**: 112 routines, 41149 bytes; largest `InlineInlinee` 2335, `GetInlineCandidates` 2010, `ActualsToFormals` 1733, `CleanupInlinee` 1708, `InlCallGraphDecision` 1635, `ExamineInlinee` 1468
- **InlCollectInfo**: 20 routines, 4941 bytes; largest `FUN_10083d52` 2013, `InlCollectInfo` 632, `FgFindDominatedGraph` 439, `InlCollectBlockCmpInfo` 434, `InlParamBasedLeafHelper` 215, `FbvNextEx` 184

## 05 Who may touch what: alias sets and definitions

- **ItfBuildInterference**: 183 routines, 66000 bytes; largest `ComputeReachesAndAliases` 9279, `MapPointsAtSets` 4656, `ComputeReachingDefs` 3645, `ComputePointsAtSets` 2829, `ItfSummarizeFuncInterf` 2656, `ComputeAddressTaken` 2229
- **ItfFuncInterf2**: 16 routines, 4347 bytes; largest `ItfFuncInterf2` 3715, `SsrTreeCompressTree` 118, `SsrTreeAddSymToTree` 98, `SsrTreeFindSymInTree` 61, `SsrTreePopulateBvSyms` 56, `ItfGetPas` 52
- **GoptRebuildSdsu**: 20 routines, 12152 bytes; largest `GdfInstrSdsu` 3505, `GdfCalcLiveDead` 2295, `GdfLiveVariableAnalysis` 1435, `GdfKillSym` 1339, `GdfGenAliases` 544, `GdfBuildSdsu` 494

## 06 Flow graph and block order

- **ReadFunction**: 1 routines, 330 bytes; largest `ReadFunction` 330
- **MTDependencyGraph::MarkCalleesBottomupSafe**: 2 routines, 316 bytes; largest `MTDependencyGraph::MarkCalleesBottomupSafe` 269, `CompilingDynamicInitializer` 47
- **WrnPrepareFlowGraph**: 15 routines, 1193 bytes; largest `LpFindNaturalLoop` 256, `LpSortBlockList` 200, `LpBuildLoopGraph` 168, `FgNaturalLoopRecog` 98, `WrnFixExitGotoArcs` 95, `LpGetBlockStackElement` 64
- **FgNaturalLoopRecog**: 3 routines, 732 bytes; largest `LpCanonicalizeLoops` 533, `GrInitDFOWalk` 113, `FgNumberBlocksDFO` 86
- **WrnVirtualConstantFoldCompare**: 3 routines, 589 bytes; largest `FUN_10101177` 280, `WrnVirtualConstantFoldCompareMarkArcs` 206, `WrnVirtualConstantFoldComparePropagateVisited` 103
- **FgBuildFlowGraph**: 12 routines, 1707 bytes; largest `FgCoalesceLabels` 505, `FgDeleteUnusedLabels` 251, `FgCoalesceLabelGroup` 164, `FgTransferLabelRefsNoRemove` 130, `Tuple::AddToBranchList` 126, `Tuple::ReplaceBranchTarget` 96
- **FgDFOReorderLoopRecogEx**: 54 routines, 9653 bytes; largest `LgZtripTest1` 1532, `FgFlowOpts` 1457, `LgBuildLoopGraph` 514, `LgMakeLandingPad1` 367, `FgSplitBlock` 357, `LgRemoveBreakBlocks1` 350
- **SizeOptBlock**: 36 routines, 10773 bytes; largest `SzoHiGarbage` 1480, `SmdResizeWorthIt` 1115, `SzoResizeCmp` 1082, `SzoHiZero` 1011, `SzoReplace` 584, `SzoLeafChangeable` 580
- **SzoWidenImmediates**: 1 routines, 540 bytes; largest `SmdWidenImmediate` 540
- **FgDoEarlyLateFlowOptsOnce**: 5 routines, 1669 bytes; largest `FgDoEarlyLateFlowOptsOnce` 794, `FgFixInvertedBranches` 302, `FgRemoveJumpToNextInstr` 291, `FgRemoveChainCondUncondBranches` 209, `FgRemoveLabelIfUnused` 73
- **OpeqBitAssigns**: 4 routines, 559 bytes; largest `OpeqTryBitAssignRewrite` 365, `OpeqSearchForAndOfOpr` 102, `MscAvoidGlobalRefetching` 66, `OptHasConst` 26
- **PropagateLoopFilter**: 4 routines, 1041 bytes; largest `WrnPropagateOneLoop` 532, `WrnGetLoopMayNotIter` 238, `WrnKnowableValueAnalysis` 224, `FUN_10101e14` 47

## 07 Global optimizer, first part: constants, copies, dead stores

- **GlobalOptimize**: 1 routines, 496 bytes; largest `GlobalOptimize` 496
- **GoptSimpleConstantFoldFunc**: 7 routines, 5260 bytes; largest `GoptConstantFold` 2533, `GoptCompareSpecialCase` 1065, `SymCmpSym` 528, `OptApplyIntArith` 483, `OptApplyFloatArith` 446, `GoptSimpleConstantFoldFunc` 184
- **GoptCanonicalize**: 10 routines, 6709 bytes; largest `GoptCanonicalize` 4822, `Tuple::ReplaceAndUnlinkSrc` 453, `GoptCanonMbAssign` 411, `GoptCheckTooCheapCse` 381, `Tuple::QueryCallSideEffect` 250, `GCAddIsInteriorPointer` 209
- **GoptReverseCopyProp**: 4 routines, 1161 bytes; largest `GoptReverseCopyProp` 961, `GoptReferencedInFlow` 93, `GoptQuickInstrPostDominates` 76, `GoptListTerm` 31
- **HshInit**: 3 routines, 1664 bytes; largest `HshInit` 1428, `SbvCount` 196, `Allocate<13,IndirMap>` 40
- **GdfRemoveDeadStores**: 21 routines, 18805 bytes; largest `GdfRemoveDeadStores` 6714, `GdfInstrLiveDead` 6184, `GdfModifyLoopBottomLiveOut` 1798, `GdfUpdateDeadKillForAliasedSyms` 941, `FUN_100a1c3e` 851, `GdfCalcUserNonEquivBaseSyms` 739
- **GoptSingleUseCopyProp**: 31 routines, 7520 bytes; largest `GoptSingleUseCopyProp` 3876, `GoptSingleUseCpropUse` 946, `GoptSummarizeExpression` 467, `GoptSingleUseCopyPropLegal` 302, `SduMoveExpr` 218, `ItfSymsTotalInterf` 192
- **SsaSearchCmovs**: 4 routines, 773 bytes; largest `SsaSearchCmovs` 263, `SsaValidateCmovBlock` 258, `SsaSearchCmovIndirs` 198, `SsaVisitExpressionTree` 54
- **SsaComputeForwardEdges**: 3 routines, 1350 bytes; largest `SsaFillForwardVects` 544, `SsaAllocateForwardVects` 451, `SsaComputeForwardVectSizes` 355
- **SsaOptimizeEnd**: 2 routines, 609 bytes; largest `SsaOptimizeEnd` 447, `SsaColor` 162
- **GoptQuickConstantFoldCompare**: 3 routines, 2538 bytes; largest `GoptConstantFoldCompareBlk` 2468, `GoptQuickConstantFoldCompare` 44, `GoptSideEffectsInRange` 26
- **OptFuncExpr**: 8 routines, 1501 bytes; largest `OptIsLegalDistrib` 374, `OptShiftRightByOffset` 254, `OptRenameLeafTmpRegs` 244, `OptIsPureTree` 225, `__alldvrm` 223, `FUN_102af106` 97

## 08 Global optimizer on SSA form

- **SsaOptimize**: 1 routines, 469 bytes; largest `SsaOptimize` 469
- **SsaOptInitialize**: 3 routines, 1196 bytes; largest `SsaOptInitialize` 574, `SsaOptInitializeInstr` 434, `SsaComputeDomTree` 188
- **SsaConstructIDF**: 1 routines, 779 bytes; largest `SsaConstructIDF` 779
- **SsaGoptRename**: 54 routines, 25743 bytes; largest `SsaGoptPageInPhis` 2222, `SsaGoptRenameRvals` 1727, `SsaInsertVirtualDominanceFrontier` 1478, `SsaLoptRenameRval` 1463, `SsaGoptRenameLvals` 1438, `SsaGoptOptimize` 1304
- **SsaPostPass**: 3 routines, 604 bytes; largest `SsaPostPass` 424, `SsaRemoveDeadPhis` 103, `SsaPartiallyAvailable` 77
- **SsaPartiallyAvailable**: 5 routines, 1869 bytes; largest `SsaMarkWebsOfUselessPhis` 781, `SsaGoptPartial` 696, `SsaMarkWeb` 280, `SsaMarkInitialUselessPhis` 60, `SsaPotentialPRE` 52
- **SsaOptimizeAliasedEnd**: 1 routines, 448 bytes; largest `SsaOptimizeAliasedEnd` 448
- **SsaComputeDomTree**: 2 routines, 649 bytes; largest `SsaDeriveDomTree` 634, `PtInlClrAllRemainderBlocks` 15
- **FUN_10158a01**: 7 routines, 1097 bytes; largest `SsaDetermineRewrittenDef` 364, `SsaOptPushDef` 229, `SsaRewriteAliasedDef` 131, `SsaRewriteRval` 123, `SsaRewriteAliasedUse` 109, `SsaRewritePhiLval` 79

## 09 Vectorizer and dependence tests

- **Vectorize_Finish**: 116 routines, 52433 bytes; largest `OptPeeps` 6698, `OptPureExpr` 3805, `FactCanonSort` 1756, `OptExpr` 1737, `OptRebuildTuples` 1570, `Tuple::CmpInstrs` 1361
- **DataDependence::DD_BuildGraph**: 37 routines, 7592 bytes; largest `DataDependence::DD_TrapezoidalAnalysisBuildCoefficients` 805, `DataDependence::DD_TrapezoidalAnalysisHelper` 760, `DataDependence::DD_Test_SIV` 627, `DataDependence::DD_IsSIV` 575, `DataDependence::DD_TestSeparableDependence` 416, `DataDependence::DD_TestReferences` 402
- **VNF_Init**: 48 routines, 14648 bytes; largest `VNF_AnalyzeAndCreateDoLoops` 2324, `LurLinearTestWithAnalysis` 2161, `LurDeriveReduction` 815, `LurTmpRestrictToSi32` 769, `VNF_CanEnterDoLoopForm` 649, `VNF_FactorUpperBound` 644
- **Vectorize**: 81 routines, 26259 bytes; largest `VECT_CommitToSimpleVectorCodeGen` 6050, `VNF_TransformToTuple` 1738, `LOOP_StripMine` 1468, `VECT_LoopIsGoodCandidate` 1268, `DataDependence::DD_RuntimeChecks` 942, `VECT_DemoteFPConvert` 876
- **DataDependence::DD_ParseStmt**: 25 routines, 6413 bytes; largest `DataDependence::DD_CreateEquations` 2630, `DataDependence::DD_AddReferenceToLoopNest` 633, `VECT_IsInvariantStructAccess` 494, `DataDependence::DD_HoistStructAccessesInAddressExpressions` 470, `DataDependence::DD_CreateEquations_ParseArrayBase` 363, `DataDependence::DD_SimplifyAndClassifyEquations` 269

## 10 Global optimizer, second part: common expressions, assertions, blocks

- **GdfInsertAssertions**: 8 routines, 4093 bytes; largest `GdfInsertAssertion` 1766, `ItfPartialInterf` 1173, `GdfInsertAssertions` 714, `HshUpdateKillLists` 210, `HshEnter` 76, `Tuple::MakeHshBinary` 72
- **FUN_1009c460**: 1 routines, 1523 bytes; largest `FUN_1009c460` 1523
- **MscAvoidStoreForwardStalls**: 3 routines, 1956 bytes; largest `MscAvoidStoreForwardStalls` 1681, `MscAvoidBackArcStoreForwardStall` 159, `ItfSimplePasIndex` 116
- **GCPropogateGCRefs**: 2 routines, 435 bytes; largest `GCPropogateInstrGCRefs` 303, `GCPropogateGCRefs` 132
- **HshBuildTable**: 35 routines, 19015 bytes; largest `HshEnterAssign` 5289, `HshBuildTable` 3388, `HshUpdateKillVectors` 1854, `HshInsertKill` 1775, `HshFindEntry` 1309, `HshEnterAssertion` 813
- **GdfInsertArtificialAssigns**: 2 routines, 1721 bytes; largest `GdfInsertArtificialAssign` 1550, `GdfInsertArtificialAssigns` 171
- **WpaRangeGlobopt**: 8 routines, 2241 bytes; largest `WpaSetRangeHelper` 598, `WpaRangeGlobopt` 523, `WpaGenRangeFromAssume` 332, `WpaGetSSARangeInfo` 328, `WpaSetRangeDesc` 207, `WpaRangeCanSkipConvert` 129
- **GoptOptimizeBlock**: 45 routines, 23690 bytes; largest `GoptUpdateAvail` 2623, `GoptCanCopyValue` 2515, `GoptRehashLexicalHelper` 2126, `GoptRehashDst` 1886, `GoptOptimizeBlock` 1747, `GoptCopyPropagation` 1740
- **btopt::btopt**: 26 routines, 10566 bytes; largest `btopt::BtCodeGen` 2243, `btopt::BTComputeSATs` 1285, `btopt::BtSunflowerCheck` 966, `btopt::BtCheckBlock` 909, `btopt::BtCreateCmpJccBlk` 838, `btopt::BtAddInterval` 659
- **GoptRemoveAssumes**: 1 routines, 350 bytes; largest `GoptRemoveAssumes` 350
- **GdfAvailableExpressions**: 7 routines, 6864 bytes; largest `GdfUpdateGenKillForAvail` 4052, `GdfCalcAvail` 1994, `GdfAvailableExpressions` 398, `GdfKillAliasesSym` 130, `GdfKillExpr` 108, `GdfKillAssigns` 101
- **GoptCleanUp**: 3 routines, 1856 bytes; largest `GoptCleanUp` 1652, `LoptRemoveBlockMoveInitType` 151, `Tuple::IsShiftOp` 53
- **GoptCanonicalizeMinMaxOpquestion**: 1 routines, 436 bytes; largest `GoptCanonicalizeMinMaxOpquestion` 436
- **SsaPruneAliasedPhis**: 3 routines, 583 bytes; largest `SsaPruneAliasedPhis` 479, `SsaIsUselessAliasedPhi` 55, `std::list<std::pair<char_const*_const,unsigned_int>,UTCPoolAllocator<4,std::pair<char_const*,unsigned_int>_>_>::erase` 49
- **GoptRevertMinMaxOpquestion**: 1 routines, 425 bytes; largest `GoptRevertMinMaxOpquestion` 425
- **GdfMarkRegionConstants**: 3 routines, 1589 bytes; largest `GdfMarkRegionConstantsLoop` 1385, `GdfMarkRegionConstants` 133, `GdfCalcUserSyms` 71
- **GoptSortRegionConstants**: 1 routines, 464 bytes; largest `GoptSortRegionConstants` 464
- **GoptUpdateDataFlow**: 3 routines, 705 bytes; largest `GoptUpdateDataFlow` 349, `GoptBuildConservativeReaching` 193, `GoptCheckLoop` 163
- **SsaOptRangeCheck**: 2 routines, 448 bytes; largest `SsaBuildIndirBvs` 297, `SsaIsIndirRangeChecked` 151

## 11 Loops: counts, strength reduction, unrolling

- **GoptOptimizeLoop**: 181 routines, 51797 bytes; largest `LoptFindCandidates` 2723, `LoptScalarReplace` 2539, `LoptFindNonInductionVariables` 1981, `LoptBuildAddressModes` 1975, `LoptBlockMoveInit` 1902, `LoptInsertIVUpdates` 1327
- **LurUnroll**: 76 routines, 16615 bytes; largest `LurTryReplaceShiftByRotate` 913, `LurHoistConverts` 712, `LurStrengthReduceInitialValue` 700, `LurDetermineDoUnrollAmount` 673, `LurTryStrengthReduceVar` 617, `LurClassifyNests` 574
- **LurUnrollLoop**: 42 routines, 10986 bytes; largest `LurCalculateFinalValues` 951, `LurGuardAndPeel` 923, `LurUnrollModuloDoLoop` 832, `LurInsertTripCountCode` 723, `DisamCalcBinary` 684, `LurNeedDuplicateZeroTripTest` 623
- **LurBlockMoveInit**: 12 routines, 1991 bytes; largest `LurBlockCandidateValid` 453, `LurAddressExpressionIsLinear` 354, `LurIsLinearAddress` 228, `LurQualifyAssign` 198, `LurAddressExpressionOfOperandIsLinear` 170, `LurTempDefIsMoveCandidate` 162

## 12 Behind the optimizer: updates in place, addresses, questions, products

- **dop2_PreLowerGlobalOpts**: 1 routines, 984 bytes; largest `dop2_PreLowerGlobalOpts` 984
- **RefOptimizeLifetimes**: 5 routines, 395 bytes; largest `RefCountingOpt::OptimizeLifetimes` 169, `std::_Tree<std::_Tmap_traits<int,RefLifetimeInfo*,std::less<int>,UTCPoolAllocator<8,std::pair<int,RefLifetimeInfo*>_>,0>_>::erase` 129, `RefOptimizeLifetimes` 53, `RefCounting::RefCounting` 24, `std::_Tree<std::_Tmap_traits<int,RefLifetimeInfo*,std::less<int>,UTCPoolAllocator<8,std::pair<int,RefLifetimeInfo*>_>,0>_>::_Tidy` 20
- **GdfInitFlowGraph**: 1 routines, 1284 bytes; largest `GdfInitFlowGraphNode` 1284
- **GrgIdentifyCandidates**: 3 routines, 919 bytes; largest `TupleType::GetIndex` 519, `GrgIdentifyCandidates` 316, `TyMdCanEnReg` 84
- **Opeq**: 10 routines, 2259 bytes; largest `opeq_tuple` 805, `deep_opeq` 346, `opeq_tryToCreateOpeq` 253, `opeq_optimize` 251, `FUN_102aef9a` 244, `Opeq` 148
- **Mul2Shift**: 5 routines, 1045 bytes; largest `Mul2Shift` 592, `MsInit` 235, `MsIntConsiderDiv` 102, `MsOpmul` 69, `MsIntDivide` 47
- **MsInit**: 2 routines, 311 bytes; largest `__allrem` 178, `MsLookup` 133
- **MscConvertVolatileOps**: 3 routines, 494 bytes; largest `MscConvertVolatileOps` 335, `Tuple::ReplaceSrcVolatile` 91, `MscMovableInRange` 68
- **AddrModes**: 9 routines, 5767 bytes; largest `BuildAddr` 3944, `AddrModes` 829, `Tuple::MakeIndir` 327, `MscVolatileCleanup` 251, `LoadIndirs` 123, `Tuple::MakeEa` 119
- **MscBuildQuestion**: 11 routines, 2265 bytes; largest `MscQuestionCanBuild` 781, `BuildQuestion` 465, `MscAvoidGlobalRefetchingSym` 233, `MscBuildQuestion` 212, `BuildQuestion` 115, `MscQuestionMatchLhs` 108
- **RdrConstantVectorInitToIntrin**: 3 routines, 1003 bytes; largest `RdrConstantVectorInitToIntrin` 766, `RdrConstantVectorInitHelper` 162, `MscGetMaximumVectorSize` 75
- **MsOpmul**: 13 routines, 2099 bytes; largest `MsGenMulShift` 580, `MsFindSequence` 450, `MsCreateRealCopy` 272, `Tuple::MakeTmpBinary` 242, `MsEmitShift` 155, `MsIntConsiderMul` 126
- **MsIntDivide**: 7 routines, 3607 bytes; largest `MsUnsignedDivide` 1007, `MsSignedDivide` 958, `MsGetUnsignedMagic64` 632, `MsGetSignedMagic64` 561, `MsGetUnsignedMagic` 309, `MsCreateMulHi` 81
- **VNF_ConstructDoLoopGraph**: 3 routines, 326 bytes; largest `VNF_WireDoLoopLinks` 177, `VNF_ConstructDoLoopGraphHelper` 103, `VNF_WalkLoopsHelper` 46
- **MscGlobalCtorOpt**: 2 routines, 2059 bytes; largest `MscGlobalCtorOpt` 2023, `CgRemoveFromOrderList` 36

## 13 Lowering to machine operations

- **Lower**: 177 routines, 70719 bytes; largest `CgiLowerIntrin` 5021, `LoConvert` 2109, `LoLowerTuple` 2018, `CgiXmmLoopForBlockIntrin` 1841, `LoDivOrRemByPow2` 1722, `CgiMMCombineArgsUsingUnpack` 1596
- **dop2_Codegen**: 1 routines, 1002 bytes; largest `dop2_Codegen` 1002
- **FgReturnValueMerge**: 1 routines, 1189 bytes; largest `FgReturnValueMerge` 1189
- **MscSetDeadParamMap**: 1 routines, 392 bytes; largest `MscSetDeadParamMap` 392
- **GSRecordVulnerableParameters**: 11 routines, 2476 bytes; largest `GSMarkParamCands` 1548, `GSInitShadowParams` 223, `GSRecordVulnerableParameters` 190, `GSVisitAllAppearancesFwd` 139, `GSMarkPtrSym` 100, `GSCleanupShadowParams` 94
- **MscPreLowerPeeps**: 6 routines, 1236 bytes; largest `CgiXmmCmpPeep` 437, `MscPreLowerPeeps` 291, `MscAddWithCarry` 263, `LoTrulySmallMB` 107, `MscLockXorPeep` 95, `FUN_101a2437` 43
- **LoProcessFormalParams**: 5 routines, 1444 bytes; largest `LoAllocFormalArgReg` 736, `LoProcessFormalParams` 430, `Tuple::MakeReg` 160, `MscStructParam` 78, `LoFindArgReg` 40

## 14 Between lowering and the registers: peepholes, early tails

- **dop2_PostLowerPreRegAllocGlobalOpts**: 41 routines, 12290 bytes; largest `PpExtraCompare` 3375, `PpEliminateMoves` 1200, `PpGenBitTest` 888, `PpTestFold` 600, `PpLocalCSE` 554, `PpZeroExtendPeep` 510
- **FgEarlyTailDup**: 14 routines, 3260 bytes; largest `FgEarlyTailDup` 834, `FgInsertAirlockBlock` 752, `Tuple::CopyOneUnique` 562, `Tuple::CopyUniqueList` 307, `FgInsertSafeAirlockBlock2` 299, `Tuple::ClearRenameTmpSyms` 98

## 15 Which values become register candidates

- **Globregs**: 81 routines, 31944 bytes; largest `ComputeLifetimes` 3601, `ReachingOccurGenKill` 2504, `RewriteAsGlobregs` 2430, `ExtractSubreg` 1930, `Enterloads` 1866, `GrgPropagateSetsBackwards` 1158

## 16 The register allocator

- **NColor**: 226 routines, 78987 bytes; largest `NColBuildInfo` 5015, `NColBestCoverage` 4414, `NColDoLiveness` 2911, `NColMdNoFoldBenefit` 2217, `NColMinimizeRangeLiveness` 1966, `NColCanon` 1880
- **NColMdPerFuncInit**: 5 routines, 1439 bytes; largest `StkSetStackAlignment` 397, `LocalizeBVs` 361, `MdmSetFramePointerRegs` 300, `NColMdSetAvailReg` 285, `NColMdClrAvailReg` 96
- **NColDetectDuplicateSpills**: 5 routines, 1602 bytes; largest `NColDdsMatchCommonPattern` 729, `NColDdsDetermineCandidatePairs` 610, `NColDdsMatchPatternX` 128, `NColDdsMatchPatternY` 102, `NColDdsDeleteCand` 33
- **LinScanRegAlloc**: 12 routines, 6555 bytes; largest `LsraProcessIntervals` 3098, `LsraBuildLocalIntervals` 1847, `LsraInitialize` 807, `LsraCreatePointKill` 256, `LsraPriQDownHeap` 131, `LsraAssignRegsAndSpills` 122

## 17 Flow behind the registers: tails, exits, jumps

- **dop2_FinalFlowOpts**: 72 routines, 19902 bytes; largest `FgCodeMotion` 2032, `FgDoCommonTailMerge` 1418, `FgCrossJumpRemove` 1057, `FgTryLoopInversion` 974, `FgTryTailMerge` 831, `FgDoCommonHeadMerge` 788
- **dop2_PostCodegenFlowOpts**: 11 routines, 4324 bytes; largest `FgDoLateFlowOptsOnce` 1942, `FgRemoveRedundantJcc` 602, `FgSimpleBranchPredict` 461, `FgDoLateFlowOpts` 458, `FgFixJccToJcc` 442, `dop2_PostCodegenFlowOpts` 114

## 18 The stack frame, prologue and epilogue

- **MdmInsertEntryExit**: 19 routines, 11734 bytes; largest `MdmGenProlog` 2655, `MdmGenEpilog` 1909, `MdmInsertEntryExit` 1230, `RestoreCallees` 1199, `SavePushCallees` 1188, `MdmSaveIntReg` 618
- **MdmInitParamShadowUsage**: 6 routines, 890 bytes; largest `MdmInitParamShadowUsage` 392, `MdmAddDummyParams` 121, `MdmUsesParamHomeLocations` 119, `SsrAlignParam` 105, `SsrChangeAlignment` 100, `MdmParamAlignment` 53
- **dop2_CodegenUpdate**: 1 routines, 486 bytes; largest `dop2_CodegenUpdate` 486
- **StackPack::StkStackAlloc**: 25 routines, 11649 bytes; largest `StackPack::ComputeLocalLiveness` 3082, `StackPack::ComputeLiveOnDef` 2516, `StackPack::ColorStackElements` 1081, `StackPack::colorElemental` 822, `StackPack::StkStackAlloc` 676, `StackPack::StkAllocateLocals` 505
- **MdmCalculateFrameInfo**: 44 routines, 14736 bytes; largest `MscShrinkWrap` 1880, `MdmCalculateFrameInfo` 1273, `MscSWPrepRestoreAirlocks` 1104, `MscSWSaveRestoreLoc` 1029, `RgnPropagateRegionsThruFlowGraph` 1015, `MdmRecalcArgSizeAndRegUsage` 995

## 19 Late peepholes on SSA form

- **SsaPrunePhis**: 3 routines, 1316 bytes; largest `SsaPrunePhis` 1063, `SsaRemoveAllUses` 198, `SsaClearPhiVisited` 55
- **dop2_CodegenFinish**: 1 routines, 375 bytes; largest `dop2_CodegenFinish` 375
- **LoFinalLower**: 7 routines, 6665 bytes; largest `LoFinalLower` 5614, `TrySignBitTestPeep` 331, `LoFinalXorRegReg` 211, `LoFinalLEAtoMOV` 201, `LoFinalAddSubToIncDecWithLiveCCIsOk` 174, `Tuple::PrependSrc` 83
- **LgoTrackZero**: 9 routines, 11531 bytes; largest `LgoEvaluateZero` 8268, `LgoCheckNConvertToPackedOperation` 1809, `LgoTrackZero` 797, `LgoRemoveOrConvertToXor` 347, `LgoPostProcess` 110, `LgoAddTuples` 69
- **LmdBegin**: 3 routines, 1582 bytes; largest `LmdBeginHandleEntry` 610, `LmdInsertExitLiveOut` 547, `LmdBegin` 425
- **SsaPeepIterations**: 1 routines, 2823 bytes; largest `SsaPeepIterations` 2823
- **PpSsaForwardHighZero**: 1 routines, 594 bytes; largest `PpSsaForwardHighZero` 594
- **PpSsaALUToLea**: 2 routines, 1606 bytes; largest `PpSsaIsAGUOperationCandidate` 843, `PpSsaALUToLea` 763
- **PpSsaMov**: 6 routines, 2721 bytes; largest `PpSsaMov` 1553, `PpSsaHigh32BitsZero` 346, `PpSsaCanReplaceByAnotherRegister` 339, `PpSsaSimpleHigh32BitsZero` 249, `FUN_101a39e9` 151, `PpDstUse` 83
- **PpSsaMovIndir**: 5 routines, 2826 bytes; largest `PpSsaMovIndir` 2382, `PpSsaCanSwapSrcs` 406, `FUN_102aba59` 17, `FUN_102aba4e` 11, `log2` 10
- **PpSsaTryRemoveMOV**: 6 routines, 3310 bytes; largest `PpSsaCanRewrite` 1308, `PpSsaRewriteByLea` 814, `PpSsaTryRemoveMOV` 556, `PpSsaTupRemove` 458, `ItfUseOrDefInRange` 91, `SsaRemoveUse` 83
- **PpSsaMoveUseUp**: 2 routines, 999 bytes; largest `PpSsaMoveUseUp` 688, `MdmCanReplaceRegWithImmed` 311
- **PpSsaSwapMovs**: 2 routines, 305 bytes; largest `PpSsaSwapMovs` 277, `Tuple::FindNextInstrBB` 28
- **PpSsaRegCopy**: 11 routines, 4355 bytes; largest `PpCanPropagateForward` 1136, `PpSsaRegCopy` 877, `MdmCanReplaceOperandWithReg` 851, `PpSsaDefInRange` 557, `PpSsaMdRegCopySubstWorthIt` 228, `PpSsaIsTailMergeCand` 213
- **PpSsaCombineStores**: 30 routines, 11906 bytes; largest `PpSsaBlockSIMD` 1817, `PpSsaIsBroadcast` 1265, `PpSsaAreBinaryOpsMatched` 780, `PpSsaCombineStores` 710, `PpSsaCanCreatePackedMemLeavesChainTable` 678, `PpSsaIsCandidateStore` 660
- **CleanSsa**: 22 routines, 9040 bytes; largest `CleanSsaMdUpdateSets` 1362, `CleanSsaOpt` 1331, `CleanSsaMdIsRedundantLoad` 1116, `CleanSsaCollectLocalInfo` 985, `CleanSsaMdSubstMem` 786, `MdmCanReplaceImmedWithReg` 666
- **PpSsaTest**: 2 routines, 1410 bytes; largest `PpSsaTest` 1383, `PpSsaFindDef` 27
- **PpSsaIndirStore**: 3 routines, 1549 bytes; largest `PpSsaIndirStore` 1285, `PpSsaTupDominatesIndir` 166, `PpSsaIndir1Covers2` 98
- **PpSsaDeadStores**: 9 routines, 3457 bytes; largest `PpSsaStKillDead` 1582, `PpSsaStCollectCandidates` 1083, `IsDeadStoreableOperation` 163, `ItfIsOnlyStackSymPas` 161, `PpSsaIsTrackedIndir` 143, `ItfPasInterferenceOffset` 102
- **LgoInitValueTable**: 2 routines, 949 bytes; largest `LgoInitValueTable` 901, `VtInit` 48
- **PpSsaIndirLoad**: 7 routines, 4618 bytes; largest `PpSsaIndirLoad` 3935, `PpSsaIndir1Compatible2` 498, `PpSsaIndir1Overlaps2` 97, `switchD_100dcb95::caseD_154` 38, `TupleType::TupleType` 31, `Tuple::get_tupleTypeBaseType` 10
- **LgoDeadCode**: 6 routines, 2476 bytes; largest `LgoDeadCode` 1006, `LmdIsSpecialInstr` 530, `LgoMarkTreeVisited` 469, `LgoCanDeleteTup` 351, `LgoMarkTreeRecurseSrc` 107, `VtIsUseCountZero` 13
- **LmdEnd**: 1 routines, 490 bytes; largest `LmdEnd` 490
- **MdmEarlyExits**: 1 routines, 834 bytes; largest `MdmEarlyExits` 834
- **MdmAvoidRetypeFaults**: 1 routines, 440 bytes; largest `MdmAvoidRetypeFaults` 440
- **PpSsaRetargetAddImmed**: 2 routines, 2807 bytes; largest `PpSsaRetargetAddImmed` 2568, `PpSsaDependencyDepth` 239
- **PpSsaHoistAddImmed**: 2 routines, 2729 bytes; largest `PpSsaHoistAddImmed` 2575, `PpSsaOperandTupleIsLive` 154
- **PpSsaFoldMemOpEqNS::PpSsaFoldMemOpEq**: 7 routines, 1359 bytes; largest `PpSsaFoldMemOpEqNS::PpSsaFoldMemOpEq` 908, `PpSsaFoldMemOpEqNS::MatchPatternHelper` 161, `PpSsaFoldMemOpEqNS::IsLoad` 134, `PpSsaFoldMemOpEqNS::MatchPattern2` 53, `PpSsaFoldMemOpEqNS::MatchPattern3` 44, `PpSsaFoldMemOpEqNS::MatchPattern1` 41
- **PpSsaExtraCompare**: 3 routines, 909 bytes; largest `PpSsaTupReplaceSrc` 410, `PpSsaExtraCompare` 279, `SsaAddAllUses` 220
- **PpSsaAddImmed**: 3 routines, 3193 bytes; largest `PpSsaAddImmed` 3030, `PpSsaNotUseCarryOverflow` 131, `PpSsaTupRemoveSrc` 32
- **PpSsaAddReg**: 1 routines, 1073 bytes; largest `PpSsaAddReg` 1073
- **PpSsaMovAddToLea**: 1 routines, 1462 bytes; largest `PpSsaMovAddToLea` 1462
- **PpSsaPackedFloatOp**: 3 routines, 383 bytes; largest `FUN_101ade81` 166, `PpSsaIsVectorConstant` 129, `PpSsaPackedFloatOp` 88
- **PpSsaLea**: 5 routines, 2834 bytes; largest `PpSsaLea` 2523, `PpSsaRetypeReg` 116, `PpCcLiveAtTuple` 95, `PpAddCcDst` 68, `PpSsaTupAppendSrc` 32
- **PpSsaTryRewriteLea**: 1 routines, 370 bytes; largest `PpSsaTryRewriteLea` 370
- **PpSsaSplitComplexLea**: 1 routines, 1744 bytes; largest `PpSsaSplitComplexLea` 1744
- **PpSsaXADD**: 2 routines, 1070 bytes; largest `PpSsaXADD` 978, `PpSsaTupReplaceSpecificDst` 92
- **PpSsaCmp**: 1 routines, 1015 bytes; largest `PpSsaCmp` 1015
- **PpSsaLengthenCompare**: 1 routines, 424 bytes; largest `PpSsaLengthenCompare` 424
- **PpSsaSrcTest**: 1 routines, 630 bytes; largest `PpSsaSrcTest` 630
- **PpSsaSignZeroExtendProp**: 1 routines, 982 bytes; largest `PpSsaSignZeroExtendProp` 982
- **PpSsaMovzxd**: 2 routines, 354 bytes; largest `PpSsaMovzxd` 218, `PpSsaExtendMov` 136
- **PpSsaMOVZX**: 1 routines, 534 bytes; largest `PpSsaMOVZX` 534
- **PpSsaShl**: 1 routines, 573 bytes; largest `PpSsaShl` 573
- **PpSsaFoldShl**: 1 routines, 1034 bytes; largest `PpSsaFoldShl` 1034
- **PpSsaSignExtend**: 1 routines, 377 bytes; largest `PpSsaSignExtend` 377
- **PpSsaSar**: 1 routines, 752 bytes; largest `PpSsaSar` 752
- **PpSsaShuffleToScalar**: 1 routines, 938 bytes; largest `PpSsaShuffleToScalar` 938
- **PpSsaShuffleToBlend**: 1 routines, 476 bytes; largest `PpSsaShuffleToBlend` 476
- **PpSsaIntExtractToStore**: 1 routines, 627 bytes; largest `PpSsaIntExtractToStore` 627

## 20 Cleaning up and the scheduler

- **MscClean**: 16 routines, 7688 bytes; largest `MscClean` 5030, `MdmGetLoadedImmed` 785, `MdmShortenLoadImmedWithReg` 371, `MdmOptimizeRedundantMoveZero` 348, `MdmRemoveOrModifyDef` 244, `MdmCanShortenLoadImmedWithReg` 204
- **Schedule**: 60 routines, 20182 bytes; largest `DagBuildGraph` 5816, `SchmdLatencyCallbacks` 1955, `SchmdDepIsBreakable` 1729, `SchmdAdjustProEpi` 938, `SchSelectInstrs` 842, `Schedule` 593
- **LoFinalRunAtEnd**: 24 routines, 8608 bytes; largest `LoFinalRunAtEnd` 3213, `LoCheckCallRetToJmp` 1150, `LoFinalTryCallRetToJmp` 1092, `TryRemoveArgumentAreaFromStackFrame` 609, `LoTestToBitTestPeep` 472, `MscWrnAvxSseMixing` 342

## 21 Encoding

- **EncEmitFunc**: 199 routines, 48014 bytes; largest `decode` 2845, `UWInsertUnwindOpcode` 1856, `EncSetOffsets` 1680, `LiListFunction` 1430, `EncProcessSymbols` 1332, `Encode` 1253
- **MdmEnsureNotIllegalEnd**: 5 routines, 596 bytes; largest `MdmEnsureNotIllegalEnd` 270, `MdmEnsureSegNotIllegalEnd` 130, `Tuple::MakeUnaryNoDst` 103, `Tuple::GetRegion` 73, `Tuple::FindNextOpcode` 20
- **dop2_EncodeAndRelated**: 1 routines, 821 bytes; largest `dop2_EncodeAndRelated` 821
- **RgnMdFindFunclets**: 15 routines, 4669 bytes; largest `RgnMdLowerRemainingEH` 1131, `RgnMdHandleFuncletIssues` 1029, `RgnMdPrepFunclet` 794, `RgnWalkRegionBoundaries` 321, `RgnMdCleanFunclets` 320, `RgnMdCloseFunclet` 247
- **RgnMdPadEh**: 6 routines, 1452 bytes; largest `RgnRemoveOpleave` 697, `RgnMdPadEh` 384, `RgnBuildStateTable` 224, `RgnMdFixUnwindLabels` 68, `get_ehinfo` 46, `RgnMdPadStateChange` 33
- **RgnDeadRegionElimination**: 3 routines, 576 bytes; largest `RgnDeadRegionElimination` 339, `RgnMdOptimize` 205, `RgnPreOrderTraversal` 32
- **PogoMdLEAFixup**: 1 routines, 512 bytes; largest `PogoMdLEAFixup` 512

## 22 Object file, unwind data, debug data

- **MEMALLO::RegisterAllocator**: 8 routines, 440 bytes; largest `std::vector<MEMALLO*,UTCPoolAllocator<48,MEMALLO*>_>::resize` 115, `std::vector<MEMALLO*,UTCPoolAllocator<48,MEMALLO*>_>::_Reallocate` 92, `std::vector<MEMALLO*,UTCPoolAllocator<48,MEMALLO*>_>::_Reserve` 69, `std::vector<std::_List_unchecked_iterator<std::_List_val<std::_List_simple_types<std::pair<unsigned_int_const_,unsigned_int>_>_>_>,std::_Wrap_alloc<UTCPoolAllocator<35,std::_List_unchecked_iterator<std::_List_val<std::_List_simple_types<std::pair<unsigned_int_const_,unsigned_int>_>_>_>_>_>_>::_Grow_to` 46, `std::_Uninit_move<unsigned_long*,unsigned_long*,UTCPoolAllocator<8,unsigned_long>,unsigned_long>` 41, `std::vector<unsigned_long,UTCPoolAllocator<8,unsigned_long>_>::_Umove<unsigned_long*>` 31
- **MainContReal**: 1 routines, 671 bytes; largest `MainContReal` 671
- **ModGetILMap**: 1 routines, 605 bytes; largest `ModGetILMap` 605
- **ilmap_open**: 2 routines, 520 bytes; largest `FMapFile` 324, `ilmap_open` 196
- **CreateSpecialSymbols**: 8 routines, 1211 bytes; largest `newnametabwithname` 646, `libname` 319, `ModHashName` 62, `pstrdup` 50, `MscCreateGlobalSecurityCookie` 47, `MdmCreateImageBase` 46
- **InlInit**: 2 routines, 984 bytes; largest `InlInitNativeByte` 515, `InlInitNative` 469
- **InlInitNative**: 1 routines, 366 bytes; largest `InlInitUsrSetting` 366
- **InitFindGlobalReadySyms**: 4 routines, 1311 bytes; largest `walk_syms_with_context` 816, `foreach_ssr` 183, `InitFindGlobalReadySymsHelper` 160, `initializers_available` 152
- **MscMakeDummyFuncSymbol**: 10 routines, 312 bytes; largest `BottomUpInformation::CanWriteRealValue` 37, `BottomUpInformation::set_ipNoGlobalStateMods` 37, `BottomUpInformation::set_ipSafeGlobalNotKilled` 34, `BottomUpInformation::set_ipSafeGlobalNotRefd` 34, `BottomUpInformation::set_ipHasOnlyCanCseIntrinsics` 34, `BottomUpInformation::set_ipNoUnknownRefs` 33
- **WorkerThreadMain**: 1 routines, 307 bytes; largest `WorkerThreadMain` 307
- **WorkQueueBase<tagSYMBOL*>::Dequeue**: 13 routines, 1260 bytes; largest `std::_Tree<std::_Tmap_traits<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>,std::less<tagSYMBOL*>,UTCPoolAllocator<48,std::pair<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>_>,0>_>::_Insert_at<std::pair<tagSYMBOL*_const,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>&,std::_Tree_node<std::pair<tagSYMBOL*_const,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>,void*>*>` 318, `std::_Tree<std::_Tmap_traits<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>,std::less<tagSYMBOL*>,UTCPoolAllocator<48,std::pair<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>_>,0>_>::_Insert_hint<std::pair<tagSYMBOL*_const,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>&,std::_Tree_node<std::pair<tagSYMBOL*_const,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>,void*>*>` 194, `WorkQueueBase<tagSYMBOL*>::Dequeue` 178, `std::map<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>,std::less<tagSYMBOL*>,UTCPoolAllocator<48,std::pair<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>_>_>::operator[]` 130, `std::_Tree<std::_Tmap_traits<tagMOD*,WARNING_TABLE,std::less<tagMOD*>,UTCPoolAllocator<48,std::pair<tagMOD*,WARNING_TABLE>_>,0>_>::_Rrotate` 72, `std::_Tree<std::_Tmap_traits<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>,std::less<tagSYMBOL*>,UTCPoolAllocator<48,std::pair<tagSYMBOL*,std::pair<_LARGE_INTEGER,_LARGE_INTEGER>_>_>,0>_>::_Lrotate` 70
- **startproc**: 4 routines, 580 bytes; largest `SymInit` 308, `InlSetConsts` 106, `SbvFreeList` 99, `RegInit` 67
- **SymInit**: 2 routines, 1264 bytes; largest `SymAlloc` 972, `SymAllocPool` 292
- **FUN_100a91a2**: 1 routines, 923 bytes; largest `FUN_100a91a2` 923
- **switchD_100a951d::caseD_52c**: 1 routines, 1558 bytes; largest `switchD_100a951d::caseD_52c` 1558
- **LgoOptimizeBackward**: 5 routines, 1294 bytes; largest `LgoGenerateDUChains` 494, `LmdComputeSrcHighDead` 433, `LmdDeadExtendToMoveWorthIt` 136, `LmdTryDeadExtendOpt` 118, `LgoGetDstHighDead` 113
- **MscRecordInterProcRegInfo**: 3 routines, 338 bytes; largest `MscCollectUsedRegs` 223, `MscCanCollectInterProcRegInfo` 94, `BottomUpInformation::get_ipKilledRegsBv` 21
- **MTDependencyGraph::MarkCompleted**: 3 routines, 365 bytes; largest `MTDependencyGraph::DoOutlineFunctionBookKeeping` 227, `MTDependencyGraph::MarkCompleted` 91, `MTDependencyGraph::MarkEdgeCompleted` 47
- **obj_end**: 72 routines, 20156 bytes; largest `coff_symbol` 2394, `coff_initrec` 2163, `SymbolWrite` 1192, `coff_end` 1055, `CoffTerm` 943, `CoffProcessSection` 767
- **MscStoreMnUnmRatio**: 1 routines, 319 bytes; largest `MscStoreMnUnmRatio` 319
- **FgLowerSwitches**: 2 routines, 1358 bytes; largest `SwMdLowerJumpTable` 1334, `Tuple::IsInBranchList` 24
- **MainFinal**: 17 routines, 1447 bytes; largest `ExitCleanup` 589, `ModReleasePchs` 222, `realfreeallpools` 99, `MainFinal` 76, `destroy_locks` 66, `IlClose` 65
- **DestroyThreadPool**: 5 routines, 435 bytes; largest `ThreadPool::CloseThreads` 219, `std::vector<ThreadPool::Thread*,UTCPoolAllocator<48,ThreadPool::Thread*>_>::erase` 153, `HeapDelete<ThreadPool::Thread>` 23, `HeapDelete<ThreadPool>` 23, `ThreadPool::Thread::`scalar_deleting_destructor'` 17
- **EhTopologicalEhState**: 5 routines, 537 bytes; largest `EhRenameStates` 259, `EhPushState` 132, `EhPushInitialState` 74, `EhPopState` 53, `EhInitializeBlocks` 19
- **FUN_1014c9fa**: 1 routines, 374 bytes; largest `FUN_1014c9fa` 374
