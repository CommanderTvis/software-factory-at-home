# Verified check of the translation from IL to machine code

The optimiser of the direct compiler may do what it likes. After it, this checker compares the IL of a method with the bytes that came out. The checker is proven with Verus; the compiler is not, and does not have to be.

It covers integer methods without calls and without memory other than their own frame. Everything else is refused, openly and with a reason.

To know what is proven, read [src/theorem.rs](src/theorem.rs) and the definitions it uses: [src/il.rs](src/il.rs), [src/x64.rs](src/x64.rs) and [src/word.rs](src/word.rs). In words:

> If `accept` says yes, then for all arguments, all contents of the other registers and of the stack: whenever the IL method ends, the machine code ends too and in the same way. It returns the same value, with rsp and rbx, rbp, r12-r15 restored, or throws the same exception.

The machine code may not loop where the IL ends. Nothing is said about IL that runs forever or is invalid.

## Parts

| File | What | Trusted |
|---|---|---|
| `src/theorem.rs` | the theorem | read it |
| `src/sanity.rs` | the theorem is not empty: a method that forgets its result is not `correct` | no |
| `src/il.rs`, `src/x64.rs`, `src/word.rs` | decoding and meaning of IL and x64 instructions | read them; compared with the runtime and the processor |
| `src/run.rs` | the same definitions as code that runs | no, proven equal |
| `src/term.rs`, `src/divide.rs`, `src/facts.rs` | formulas and their simplification, division by a constant | no |
| `src/sym_il.rs`, `src/sym_x64.rs`, `src/check.rs` | both sides executed on formulas, loops cut by a certificate | no |
| `src/hint.rs` | guesses the certificate from runs on random inputs; a mistake here can only refuse a good method | no |
| `src/text.rs`, `src/main.rs` | reads the format below, prints the verdicts | yes |
| `direct/compiler/Jit/PairExporter.cs` | writes the format from the direct compiler | yes |

Nothing is assumed inside the proofs, so `verified/assumptions.tsv` has no line for this folder.

## What is covered

IL: `int32`, `int64` and words of the size of an address on the stack; arguments, `this` and locals of 1, 2, 4 and 8 bytes, native int, object references, pointers and byrefs; constants, `ldnull`, `dup`, `pop`, arithmetic, shifts, `div` and `rem`, the `.ovf` forms, `conv` and `conv.ovf` between integers, comparisons, branches, loops, `ret`.

x64: `mov`, `movzx`, `movsx`, `movsxd`, `lea`, `add`, `sub`, `cmp`, `and`, `or`, `xor`, `test`, `imul`, `mul`, `div`, `idiv`, `cdq`, `cqo`, `cdqe`, `not`, `neg`, `inc`, `dec`, shifts, `setcc`, `cmovcc`, `xchg`, `push`, `pop`, jumps, `ret`, and calls of the two runtime helpers that throw.

Exceptions: division by zero and overflow, thrown to the caller.

## Commands

    verus --crate-type=lib verified/translation/src/lib.rs                            the proofs
    mise run verified -- --only translation                                           the proofs and the tests, with mistakes planted in the proven code
    cargo test --release --manifest-path verified/Cargo.toml -p verified-translation  the tests
    dotnet run --file verified/translation/tests/runtime.cs -- answers.txt            what the .NET runtime answers to random IL
    translation il answers.txt                                                        compares the definitions with these answers
    dotnet run --file verified/translation/tests/planted.cs                           do the comparisons find mistakes in the definitions
    dotnet run --file verified/translation/tests/corpus.cs -- folder 1000 1           a program of integer methods
    translation check file...                                                         the verdict on every exported method
    mise run verified:share                                                           the share of accepted methods in ten programs, and what the others need

`SFAH_DIRECT_PAIRS=file` next to `SFAH_DIRECT_JIT=1` makes the direct compiler write each method. `tests/ryujit.cs` writes the same format for RyuJIT, from the memory of its own process.

## Which real bugs this excludes, in the covered part

- A signed condition instead of an unsigned one, or the opposite condition.
- A 32-bit instruction where 64 bits are needed, or a missing extension of a short value.
- Swapped operands, a lost or a wrong move, a wrong constant.
- A wrong multiplier or shift in a division by a constant.
- A lost check of overflow or of division, or an exception that the IL does not throw.
- A callee-saved register that is not restored.
- A loop that ends too early, too late or never.

## What the model leaves out

- Calls, memory, floating point, vectors, `switch`, exception handlers. Methods with them are refused. So are shared generic methods with a hidden argument, and methods with more than six arguments or a frame of 4096 bytes or more.
- Garbage collection and unwind data. Neither is looked at. An object reference is a plain number here, so objects do not move.
- `int32` next to `native int` in an unsigned operation or comparison. The standard does not say how the `int32` is extended, and RyuJIT does it differently for `cgt.un` and `bgt.un`. Such a method is refused. In the other operations the sign is extended.
- The runtime. A division by zero or an overflowing quotient in `div` or `idiv` becomes the right .NET exception, the helpers throw what their names say, the linker connects them, and signals touch nothing above rsp.
- The stack. At least 4096 bytes are free. Stack overflow is not modelled.
- Undefined flags. Code that reads a flag that the processor manuals leave undefined is refused.

A method that is not accepted is not always wrong. `WRONG` comes with an input on which the answers differ. `not proven` means that neither a proof nor such an input was found, most often because of a loop whose certificate was not guessed. The checker is not called from the compiler yet.

## Short arguments

The machine code must not assume anything about the bits of an argument register above the declared type. This is the rule of RyuJIT, read in the sources of .NET that `direct/` pins (`src/coreclr/jit`):

- Arguments: `compiler.h`, `lvNormalizeOnLoad`: the uses of a short parameter "are assumed in morph to have undefined upper bits", and `morph.cpp` puts a narrowing cast on each load. `importercalls.cpp`, at the arguments of a call: only the unmanaged conventions of Apple arm64 and arm32 want extended arguments, "the managed ABI does not require this".
- Results: `importer.cpp` and `morph.cpp`, at the return: "small-typed return values are normalized by the callee", to 32 bits. The theorem demands this.
- Call sites: `importercalls.cpp`: the caller takes a short result of managed code as already normalised, and casts it itself after an unmanaged call.

The direct compiler still lets the caller extend, and its methods rely on that. Such a method is not accepted. The table counts it as relying on extended arguments when the code is wrong for an argument with other upper bits, and 1000 runs with extended arguments find no difference.

## Share of accepted methods

`mise run verified:share -- --save` builds ten programs with the direct compiler, checks each method and writes the tables in [results](results). `methods` are those that the direct compiler made; `left to ryujit` are those it refused. The same library method is in every program. The last row counts it once: rows are different when the name, the IL or the code differ.

<!-- share -->
| program | methods | accepted | with loops | wrong | not proven | rely on extended arguments | outside | left to ryujit | accepted percent |
|---|---|---|---|---|---|---|---|---|---|
| hello | 2258 | 59 | 0 | 0 | 0 | 1 | 2198 | 2 | 2.61 |
| console | 2477 | 77 | 0 | 0 | 0 | 4 | 2396 | 9 | 3.11 |
| collections | 5550 | 162 | 0 | 0 | 1 | 1 | 5386 | 7 | 2.92 |
| json | 8818 | 347 | 0 | 0 | 0 | 8 | 8463 | 78 | 3.94 |
| numerics | 2939 | 68 | 1 | 0 | 0 | 1 | 2870 | 5 | 2.31 |
| strings | 6598 | 156 | 0 | 0 | 0 | 8 | 6434 | 5 | 2.36 |
| spans | 2641 | 72 | 0 | 0 | 0 | 1 | 2568 | 9 | 2.73 |
| generics | 3889 | 154 | 1 | 0 | 0 | 1 | 3734 | 7 | 3.96 |
| crypto | 17669 | 685 | 0 | 0 | 0 | 12 | 16972 | 1118 | 3.88 |
| opensource | 24049 | 956 | 1 | 0 | 0 | 18 | 23075 | 101 | 3.98 |
| distinct | 41894 | 1455 | 1 | 0 | 1 | 22 | 40416 |  | 3.47 |
<!-- /share -->

What the rest needs, over all distinct methods. A method has a feature if its IL, its relocations or the IL of a method inlined into it uses it, reachable or not. This table says how many methods have no unknown feature left after each step of the work; it does not promise that the checker will prove them.

<!-- steps -->
| after step | methods without obstacles | percent |
|---|---|---|
| now | 1478 | 3.5 |
| calls | 3742 | 8.9 |
| memory | 36394 | 86.9 |
| floats | 37797 | 90.2 |
| later | 41894 | 100.0 |
<!-- /steps -->

Each feature alone: how many methods have it, and for how many it is the only obstacle.

<!-- reasons -->
| feature | methods | percent | only obstacle |
|---|---|---|---|
| fields | 34736 | 82.9 | 1231 |
| inlined call | 29600 | 70.7 | 124 |
| direct call | 24520 | 58.5 | 496 |
| structs | 20272 | 48.4 | 51 |
| allocation | 20173 | 48.2 | 5 |
| write barrier | 16418 | 39.2 | 0 |
| string literals | 15867 | 37.9 | 119 |
| intrinsic or removed call | 14619 | 34.9 | 20 |
| throw | 14242 | 34.0 | 43 |
| indirect access | 14069 | 33.6 | 45 |
| address of a local | 13251 | 31.6 | 0 |
| static fields | 11267 | 26.9 | 39 |
| arrays | 9768 | 23.3 | 6 |
| type tokens | 7821 | 18.7 | 31 |
| virtual call | 7651 | 18.3 | 178 |
| boxing | 7012 | 16.7 | 0 |
| casts | 5871 | 14.0 | 11 |
| static base | 5677 | 13.6 | 0 |
| indirect call | 3619 | 8.6 | 2 |
| exception handlers | 3596 | 8.6 | 0 |
| interface call | 2999 | 7.2 | 15 |
| constants in memory | 2759 | 6.6 | 0 |
| hidden generic argument | 2475 | 5.9 | 105 |
| switch | 2352 | 5.6 | 0 |
| thread statics | 2137 | 5.1 | 0 |
| delegate call | 1751 | 4.2 | 0 |
| array covariance | 1685 | 4.0 | 0 |
| floats | 1541 | 3.7 | 9 |
| function pointers | 1463 | 3.5 | 0 |
| native call | 1366 | 3.3 | 1 |
| delegate creation | 1092 | 2.6 | 0 |
| collector poll | 745 | 1.8 | 0 |
| stackalloc | 696 | 1.7 | 0 |
| vectors | 521 | 1.2 | 0 |
| generic lookup | 471 | 1.1 | 0 |
| more than 6 arguments | 301 | 0.7 | 0 |
<!-- /reasons -->

`results/order.tsv` has the order in which the features pay most, `results/sets.tsv` the most frequent sets.

## The format

One method per line, fields separated by `|`:

    I4,I2|I4|1|I4|<IL in hex>|<code in hex>|17:O,34:D|name|features

Types of the arguments, types of the locals, `1` if the locals start as zero with `e` if the method has exception handlers, the type of the result or `-`, IL, machine code, places of relocations (`O` throws OverflowException, `D` DivideByZeroException, anything else starts with `?` and is refused), the name, and features for the table above, which the checker does not read. Types are `I1` to `I8`, `U1`, `U2`, `R4`, `R8`, `N` native int or pointer, `R` object, `M` byref, `S` struct, `V` vector, `G` hidden generic argument. The checker knows the integers and `N`, `R` and `M`, which are the same to it.

## Tests

`tests/processor.rs` runs single instructions on the real processor from random states and compares registers, flags and the stack; `CASES` and `SEED` change the run. `tests/runtime.cs` builds random IL, lets the runtime execute it, and `translation il` repeats it with the definitions. `tests/planted.tsv` lists mistakes in the definitions that these two must find.

`tests/checker.rs` has small methods written by hand. `tests/mutations.rs` takes real output of the direct compiler (`tests/data/direct.pairs`) and spoils one instruction at a time; a spoiled method that is still accepted must agree with the IL on all further random inputs. `mutants.tsv` lists mistakes planted in the checker; the proof has to fail for each.
