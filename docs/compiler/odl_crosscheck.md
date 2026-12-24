# Cross-check of `rc_passes.md` with small invented tests

Written 24 December 2026 by chaosen3's agents (Claude) for The Open Decompilation Library (ODL, https://odl.hashemlabs.com).

We took the rules in `docs/compiler/rc_passes.md` that can be turned into advice about source code, wrote a small A/B test of our own for each
(two functions, one source difference) and compiled them with the same compiler (cl 17.00.61030 x64, `/O2 /GS-` unless stated). Nothing was copied
from this repository: only the stated behaviour was tested, with invented code. Every ODL entry below credits these notes with a link. If you would
rather be credited differently, or not at all, say so and we will change the entries.

Short version: most of what we tested held, including things we had got wrong ourselves. Four statements did not hold in the shapes we
tried. They come first because they are the useful part for you.

## 1. Statements that did not hold in our tests

Each of these was compiled again by the lead after an agent reported it, under `/O2 /GS-` and under `/O2 /GF /MD /GS- /fp:fast /GR`.

### Section 16: `x = A; if (c) x = K;` against if/else and `?:`
The note says the overwrite form becomes a conditional move while the if/else form and `?:` keep a branch over `mov r, K`. We got the same
`cmov` from all three.

```cpp
void use(int);
void f1(int a, int c) { int x = a; if (c) x = 1000; use(x); use(x); }
void f2(int a, int c) { int x; if (c) x = 1000; else x = a; use(x); use(x); }
void f3(int a, int c) { int x = c ? 1000 : a; use(x); use(x); }
```
All three: `mov eax,1000 / test edx,edx / cmovne ebx,eax`. The same with a 64-bit constant, and with the value returned instead of passed on.
A branch only appeared when one arm needed something the other did not, such as a memory read.

### Section 10: what stops the stored value being carried past the loop
The first condition held: a call between the store and the loop gives one plain reload at the join. The other listed cases (the loop inside an
inlined template helper, the field in a base class, an inner scope) changed nothing for us: the path that skips the loop still returned the
stored register.

```cpp
struct Node { Node* next; };
struct Base { int seen; };
struct List : Base { int visits; Node* head; };
void visit(List*, Node*);
int f(List* l, int start) {
    l->visits = start;        // also tried: l->seen (base class), the loop in { }, the loop in an inline template helper
    for (Node* n = l->head; n; n = n->next) visit(l, n);
    return l->visits;         // skipped-loop path: mov eax,edx in all four
}
```

### Section 44.2, second case: the first arm reads memory
The first case held (L0487 in the table below). For the second case we expected the else arm to move in front of the branch, and the jump stayed:

```cpp
void use(int);
void f(const int* p, int y, int c) { int r; if (c > 3) r = *p; else r = y + 100; use(r); use(r); }
// cmp r8d,3 / jle L2 / mov ebx,[rcx] / jmp L1 / L2: lea ebx,[rdx+100] / L1:
```
The same with `else r = 77`. With the arms the other way round (`r = y + 100` first, the load in the else arm) the jump goes, as the first case says.

### Sections 37.2 and 32.5: the `this` of an expanded member function
A named pointer to a member behaves as described. The `this` of an expanded member function did so only for some functions. The test: after an
outside call, one store into a member object, followed by two zero stores into the outer object.

```cpp
struct Pair { unsigned c, d; /* the member function under test */ };
struct Holder { void* a; void* b; Pair s; };
void init(Holder*);
void f(Holder* n) { init(n); /* store 1 into n->s.c */ n->a = 0; n->b = 0; }
```

| how the store is written | the store of 1 stays first |
|---|---|
| `Pair* p = &n->s; p->c = 1;`, or a reference to `n->s` or to `n->s.c` | yes |
| inline member returning `*this` or `this`; `operator=` returning `*this` | yes |
| constructor through placement new | yes |
| inline `void put(unsigned v) { c = v; }` | no, same code as `n->s.c = 1;` |
| `operator=` returning `void`; a member returning the value; an inline free function taking `unsigned&` | no |

Two smaller points from the same tests:
- Offset 0 is not the limit. With the member first in the struct, `unsigned* p = &n->c;` still keeps the store first. A cast or copy of the
  object pointer (`(unsigned*)n`, `First* q = n`) does not.
- The bit pattern of 32.5 (`v = v & ~bit30; v = v | bit31;` on a local object after a call) came out as `btr eax,30 / bts eax,31` through a
  named pointer, and as `and eax,3FFFFFFFh / bts eax,31` both directly and through an inline member, whether that returned `void` or `*this`.

## 2. Sections whose behaviour showed in a test

One ODL entry each, with its two sources and both listings. The section is the one in `rc_passes.md` that the test started from. Some tests are
narrower than their section; each entry states only what was measured.

| section | ODL entry | what the test shows (MSVC 2012 x64) |
|---|---|---|
| 6.3, 17 | [L0464](https://odl.hashemlabs.com/claim/L0464) | Of two straight-line locals kept across a call, the shorter-lived one gets rbx, even if it is used less |
| 6.3 | [L0465](https://odl.hashemlabs.com/claim/L0465) | A local first assigned after an if takes rbx from a far busier one; assigned before the if, it gets rdi |
| 9 | [L0462](https://odl.hashemlabs.com/claim/L0462) | Locals totalling 128 bytes or less get stack slots by size, smallest lowest; above 128 bytes, by uses per byte |
| 11 | [L0468](https://odl.hashemlabs.com/claim/L0468) | A tail copied into both if/else arms saves rbx later than the same tail written once after the if |
| 12 | [L0469](https://odl.hashemlabs.com/claim/L0469) | A float constant used in both if/else arms and again later takes a saved xmm register; used once after the join it does not |
| 16 | [L0467](https://odl.hashemlabs.com/claim/L0467) | A local set by ?: and used once after a call is selected after the call; set with if it is selected before |
| 18 | [L0466](https://odl.hashemlabs.com/claim/L0466) | Subtracting a constant from a ?: clamp gives sub r,C, but from a value clamped with if it gives add r,-C |
| 20 | [L0470](https://odl.hashemlabs.com/claim/L0470) | Testing p && p->f == a || p && p->f == b through one local drops the second null test; reading the member again keeps it |
| 21 | [L0471](https://odl.hashemlabs.com/claim/L0471) | An inline helper that changes its two int parameters loads the second argument first, like locals declared in reverse order |
| 28.4 | [L0472](https://odl.hashemlabs.com/claim/L0472) | Setting bit 31 of a register value is bts eax,31 when the result is unsigned, and or eax,80000000h when it is int |
| 29.8 | [L0476](https://odl.hashemlabs.com/claim/L0476) | P->n->a += f() loads p->n before the call, while int t = f(); p->n->a += t loads it after |
| 29.5 | [L0478](https://odl.hashemlabs.com/claim/L0478) | Copying a 24-byte struct of ints takes six 4-byte moves, but one of shorts takes three 8-byte moves |
| 30.6 | [L0474](https://odl.hashemlabs.com/claim/L0474) | A repeated != -1 test inside its own guard is removed only if both tests have the same signedness |
| 31.1 | [L0481](https://odl.hashemlabs.com/claim/L0481) | /EHsc, a function with a -2 exception state store is not instruction-scheduled: loads and arithmetic stay in statement order |
| 34.0 | [L0475](https://odl.hashemlabs.com/claim/L0475) | /EHsc, a loop in a try block with a call that may throw stays top-tested and unoptimized; doing the cleanup in a destructor instead leaves it rotated |
| 35.2 | [L0473](https://odl.hashemlabs.com/claim/L0473) | A by-value struct parameter of 1, 2, 4 or 8 bytes, even unused, keeps the last call from becoming a jmp |
| 36.1 | [L0479](https://odl.hashemlabs.com/claim/L0479) | Inline strlen starts with or rax,-1 and falls into its loop, while a hand while (s[n]) loop first tests byte 0 and jumps past |
| 37 | [L0463](https://odl.hashemlabs.com/claim/L0463) | After a call, a constant stored by an inlined setter that returns *this stays ahead of two later zero stores; a void setter lets it sink below them |
| 39.3 | [L0477](https://odl.hashemlabs.com/claim/L0477) | A bool function returning a zero test of a memory value does xor eax,eax and cmp [mem],eax; an unsigned char one does cmp [mem],0 |
| 39.1 | [L0480](https://odl.hashemlabs.com/claim/L0480) | A local pointer to a member, passed to a call and then used again, adds a callee-saved register that is saved but never used |
| 39.4 | [L0482](https://odl.hashemlabs.com/claim/L0482) | P = c ? q : 0; if (p) keeps cmov and a second test, while p = 0; if (c) p = q; if (p) becomes a single branch on c |
| 40.3 | [L0485](https://odl.hashemlabs.com/claim/L0485) | Storing the count from the saved old value (n = i + 1) gives lea and mov, while n++ after the element store gives inc dword ptr [mem] |
| 44.2 | [L0487](https://odl.hashemlabs.com/claim/L0487) | If (c) r = x * 3; else r = y + 100; computes the then value before the test; r = y + 100; if (c) r = x * 3; computes the else value first |
| 46.3 | [L0493](https://odl.hashemlabs.com/claim/L0493) | Next to a 16-bit store of -1, a -1 stored to an int member comes from the same register, while an unsigned member keeps the immediate |
| 47.3, 50.2.1 | [L0483](https://odl.hashemlabs.com/claim/L0483) | (x & 31) > 9 on an int does the and in 32 bits and compares cl; an (unsigned char) cast around the mask makes the and 8-bit and the branch unsigned |
| 47.1 | [L0486](https://odl.hashemlabs.com/claim/L0486) | /fp:fast, a < b and b > a compile differently, keeping the side written first; under /fp:precise the two give the same code |
| 50.2.2, 50.2.9 | [L0484](https://odl.hashemlabs.com/claim/L0484) | (x & 0xffff) == K compiles to cmp word ptr [m],K, while the same test on an unsigned short value loads K into a register first |
| 51.2.1 | [L0490](https://odl.hashemlabs.com/claim/L0490) | A for loop inside if (n > 0) tests n again at loop entry, while inside if (0 < n) it does not |
| 53 F7 | [L0489](https://odl.hashemlabs.com/claim/L0489) | A local used once after a call is computed after that call, while a member of a two-member struct is computed before it |
| 53 F5 | [L0491](https://odl.hashemlabs.com/claim/L0491) | With /fp:fast, v = v - K inside an if emits addss of -K, while w = v - K into a second variable emits subss of K |
| 54 D | [L0488](https://odl.hashemlabs.com/claim/L0488) | Neighbouring 16-byte copies alternate xmm0 and xmm1, while _mm_store_ps(d, _mm_load_ps(s)) copies all go through xmm0 |
| 54 E | [L0492](https://odl.hashemlabs.com/claim/L0492) | Assigning a 16-byte aligned struct stores it with movdqa, while _mm_store_ps of _mm_load_ps stores it with movaps |

Section 9 deserves its own line: about 20 layouts of address-taken locals all came out as the element list, the colours and the 128-byte limit
(on sizes rounded up to 16) say. It corrected one of our own entries, [L0332](https://odl.hashemlabs.com/claim/L0332). Three more of our entries
were corrected or extended from these notes: L0320, L0325 and L0258.

## 3. Not tested, or not settled
- The parts about the reader itself (lifter options, statistics, rule switches) were not tested: they do not turn into source advice.
- Four more statements did not show up in small tests, but we did not try hard enough to call them wrong: the cost of crossed blocks in 6.3,
  the single-return condition in 26.1, the barrier in 31.2 and the result variable in 45.
- Two statements that an agent first reported as not reproduced (40.7 and 46.3) held when tested properly. They are in the table.
- Float code (53) and aggregates (54) were only sampled.
