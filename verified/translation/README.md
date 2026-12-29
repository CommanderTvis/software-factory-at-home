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
| `src/il.rs`, `src/x64.rs`, `src/word.rs` | decoding and meaning of IL and x64 instructions | read them; compared with the runtime and the processor |
| `src/run.rs` | the same definitions as code that runs | no, proven equal |
| `src/term.rs`, `src/divide.rs`, `src/facts.rs` | formulas and their simplification, division by a constant | no |
| `src/sym_il.rs`, `src/sym_x64.rs`, `src/check.rs` | both sides executed on formulas, loops cut by a certificate | no |
| `src/hint.rs` | guesses the certificate from runs on random inputs; a mistake here can only refuse a good method | no |
| `src/text.rs`, `src/bin/translation.rs` | reads the format below, prints the verdicts | yes |
| `export/0001-pairs.patch` | writes the format from the direct compiler | yes |

Nothing is assumed inside the proofs, so `verified/assumptions.tsv` has no line for this folder.

## What is covered

IL: `int32` and `int64` on the stack; arguments and locals of 1, 2, 4 and 8 bytes; constants, `dup`, `pop`, arithmetic, shifts, `div` and `rem`, the `.ovf` forms, `conv` and `conv.ovf` between integers, comparisons, branches, loops, `ret`.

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

The exporter is a patch for `direct/` at commit 5ab9a34 of the public repository. With it, `SFAH_DIRECT_PAIRS=file` next to `SFAH_DIRECT_JIT=1` makes the compiler write each method. `tests/ryujit.cs` writes the same format for RyuJIT, from the memory of its own process.

## Which real bugs this excludes, in the covered part

- A signed condition instead of an unsigned one, or the opposite condition.
- A 32-bit instruction where 64 bits are needed, or a missing extension of a short value.
- Swapped operands, a lost or a wrong move, a wrong constant.
- A wrong multiplier or shift in a division by a constant.
- A lost check of overflow or of division, or an exception that the IL does not throw.
- A callee-saved register that is not restored.
- A loop that ends too early, too late or never.

## What the model leaves out

- Calls, memory, objects, floating point, vectors, native int, `switch`, exception handlers. Methods with them are refused. So are instance methods, shared generic methods with a hidden argument, and methods with more than six arguments or a frame of 4096 bytes or more.
- Garbage collection and unwind data. Neither is looked at.
- Short arguments. The direct compiler lets the caller extend `bool`, `byte`, `short` and the like to 32 bits; RyuJIT lets the callee do it. The format says which rule holds (`x` in the third field). With `x` the theorem assumes that the caller did extend, and call sites are not checked.
- The runtime. A division by zero or an overflowing quotient in `div` or `idiv` becomes the right .NET exception, the helpers throw what their names say, the linker connects them, and signals touch nothing above rsp.
- The stack. At least 4096 bytes are free. Stack overflow is not modelled.
- Undefined flags. Code that reads a flag that the processor manuals leave undefined is refused.

A method that is not accepted is not always wrong. `WRONG` comes with an input on which the answers differ. `not proven` means that neither a proof nor such an input was found, most often because of a loop whose certificate was not guessed. The checker is not called from the compiler yet.

## The format

One method per line, fields separated by `|`:

    I4,I2|I4|1x|I4|<IL in hex>|<code in hex>|17:O,34:D|name

Types of the arguments, types of the locals, `1` if the locals start as zero with `x` if callers extend short arguments, the type of the result or `-`, IL, machine code, places of relocations (`O` throws OverflowException, `D` DivideByZeroException, anything else is refused), and the name.

## Tests

`tests/processor.rs` runs single instructions on the real processor from random states and compares registers, flags and the stack; `CASES` and `SEED` change the run. `tests/runtime.cs` builds random IL, lets the runtime execute it, and `translation il` repeats it with the definitions. `tests/planted.tsv` lists mistakes in the definitions that these two must find.

`tests/checker.rs` has small methods written by hand. `tests/mutations.rs` takes real output of the direct compiler (`tests/data/direct.pairs`) and spoils one instruction at a time; a spoiled method that is still accepted must agree with the IL on all further random inputs. `mutants.tsv` lists mistakes planted in the checker; the proof has to fail for each.
