# Verified checker of register allocation

The allocator of the direct compiler may do what it likes. After it, this checker compares the program with what was emitted: every operand of every instruction must be read from a place that really holds it. The checker is proven with Verus; the allocator is not, and does not have to be.

To know what is proven, read one file: [src/theorem.rs](src/theorem.rs). In words:

> If `check` accepts a method, then for all behaviours of its instructions, its caller and the runtime, for every start and every number of steps, the allocated code stands at the same instruction in the same world as the program, and finds exactly the operands that the program means.

An instruction is an unknown function of its operands and of the world, so equal operands give equal results, equal branches and equal effects. A register that was destroyed holds any byte. An exception may leave any instruction for any handler, and then no register and no spill slot survives.

## Parts

| File | What | Trusted |
|---|---|---|
| `src/theorem.rs` | two machines and the theorem | read it |
| `src/check.rs` | the checker and its proof | no, Verus checks it |
| `src/sanity.rs` | a wrong method, proven to be wrong: the theorem is not empty | no |
| `src/claims.rs` | the search for the facts at each block; a mistake here can only refuse a good method | no |
| `src/text.rs` | reads the format below | yes |
| `src/main.rs`, `src/explain.rs` | the command and its messages | the count and the verdict in `main.rs` |
| `src/ffi.rs` | one C function: a method as text in, 0 or a reason out; anything unclear is a refusal | yes, plain Rust outside the proofs |
| `direct/compiler/Jit/Exporter.cs` | writes the format from the direct compiler; it listens to the same calls of the code generator as the trace, see `Watcher.cs` | yes |
| `direct/compiler/Jit/Prover.cs` | calls the checker after each method; a refused method goes to RyuJIT | yes |

Nothing is assumed inside the proofs, so `verified/assumptions.tsv` has no line for this folder.

## Commands

    verus --crate-type=lib verified/regalloc/src/lib.rs                             the proofs
    cargo test --release --manifest-path verified/Cargo.toml -p verified-regalloc   the tests
    verified-regalloc file...                                                       checks exported methods, names the refused ones

`mise run direct:build` puts the library next to the compiler, which therefore needs `cargo`. Everything is off until a variable next to `SFAH_DIRECT_JIT=1` turns it on:

    SFAH_DIRECT_PROVE=1          the compiler asks the checker after each method; a path instead of 1 names another library
    SFAH_DIRECT_EXPORT=file      the compiler writes each method that it compiles

A refused method falls back openly: the log of `SFAH_DIRECT_LOG` counts it under one reason, and stderr names the method and the operand. A library that does not load stops the build with one line that says so.

`mise run direct:check -- --prove` compares programs as usual and fails if a method was refused. `mise run direct:check -- proven` checks the switch itself: a missing library stops the build, and a program with one spoiled move in every method is broken without the checker and right with it.

## Which real bugs this excludes

- A copy that is lost, too narrow, from or to the wrong place, or in the wrong order.
- A phi that gets the value of another way or the wrong constant.
- A register that a call or a division destroys while it is still needed, also in the middle of an instruction ("late" operands).
- A value of the previous turn of a loop that is taken for the new one.
- A register expected to survive into an exception handler.
- Spill slots that overlap.
- A mistake in turning parallel moves into single ones: the copies are those that the emitter announces, one by one, with its spare registers.

The last kind was found in the direct compiler: it broke a ring of moves through xmm15 and used the same xmm15 to copy from slot to slot. `tests/data/vector-cycle.ra` is what the compiler wrote for such methods. It is fixed: `Shuffler.cs` now orders the moves for the emitter and for `Verifier.cs`, and `direct/tests/programs/moves` runs such rings.

`direct/compiler/Jit/Planter.cs` (`SFAH_DIRECT_PLANT`, for tests only) spoils one move per method, records what `Verifier.cs` says and lets the method be compiled. That comparison found two more holes in it: it does not look at constants that go into a phi (a missing or a wrong constant passes), and it does not look at the width of a move.

## What the model leaves out

- What an instruction itself does. That `add` adds, that it reads only the operands and bytes listed, destroys only what is listed and reads "late" what is listed as late. The lists come from `UseList`, `RegAlloc.Clobbers` and the types, so a mistake there misleads the allocator and the checker alike. The moves inside an instruction (call arguments, shift count into rcx) belong here too. The exporter adds each operand that the emitter really asked for, so an operand missing in `UseList` is still checked.
- Folding. A load or a comparison merged into its consumer counts as part of the consumer. Whether it was allowed to move there is not checked.
- Garbage collection. The model has no moving objects: that each live reference is reported to the collector, at the right place and time, is not checked.
- The frame. Spill slots are taken to be apart from locals, saved registers, outgoing arguments and memory that other code writes. Overlap among the slots themselves is checked.
- Saved registers. That the prolog and epilog keep rbx and r12-r15 for the caller is not checked.
- SSA construction. The program side is the SSA form that enters the allocator. That it means the same as the IL is not checked here.
- The machine code. That an announced copy is encoded as the right `mov`, that a branch goes to its block and that blocks without code are skipped rightly.

## The format

Numbers only; one method after another. Register r is byte 64 * r (0-15 general, 16-31 vector), the spill area begins at 2048, `-` is no place. An operand is `value@place:width` in bytes.

    method name
    root 0 1@448:8          block 0 is entered from outside, value 1 arrives in rdi; the first root is the method
    block                   blocks are numbered in order
    phi 2 c9 4              value 2 is constant 9 by way 0 and value 4 by way 1
    c 448 192 8             copy 8 bytes from rdi to rbx; `c c9 0 4` puts constant 9 into eax
    i <1@192:8 ~2@64:4 !0-192 >3@0:8 #Call 3
                            reads value 1, reads value 2 late, destroys rax, rcx, rdx, makes value 3 in rax
    next 1/0                a way to block 1, whose phis take their argument 0
    end

Text after ` #` is for messages. Anything unknown is refused.

## Tests

`tests/cases.rs` has small methods written by hand. `tests/mutations.rs` spoils real allocations in every place, one at a time. A second, executable version of both machines (`tests/run/mod.rs`) runs each accepted spoiled method on random inputs: if a run could see the damage, the test fails. What is accepted is harmless: a copy that nobody reads, or a value that lies in two places. `examples/harmless.rs` asks the proven checker why: it takes the output of a clean and of a spoiled compiler and puts junk in place of the spoiled copy. If the method is still accepted, nobody reads that copy. If not, but it is accepted without the copy, the value was there already. Otherwise the emitter, which orders the moves anew, brought the same value another way. All this is harmless in the model only: whether the collector is told about a spoiled reference that nobody reads is not checked. `tests/ffi.rs` checks that the C function says yes only to a good method. `mutants.tsv` lists mistakes planted in the checker; the proof has to fail for each.
