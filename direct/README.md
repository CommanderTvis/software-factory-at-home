# Direct AOT compiler

Turns IL into a finished Linux x64 executable without RyuJIT, an object file or a linker. It is for the loop of an agent that publishes a NativeAOT program and tests it; releases stay with the stock compiler.

It is work in progress. What works and what is measured is in [docs/direct-aot.md](../docs/direct-aot.md) once that document exists.

## Parts

- `compiler/Jit`: the code generator. It takes the place of RyuJIT behind the same interface, so ILC's decisions about calls, layouts and lookups stay the same.
- `compiler/Link`: writes the executable, with the native runtime libraries already resolved.
- `compiler/Graph`: the whole-program analysis on all cores.
- `compiler/Resident`: the process that stays in memory and updates the program after an edit.
- `patches/`: the changes to ILC itself. The sources are downloaded, never stored here.
- `tests/`, `bench/`: programs that are built by the stock compiler and by this one and compared.

`mise run direct:build` builds the compiler. `mise run direct:build -- dev` builds it faster, but the result runs slower. Both also build the [verified checker of register allocation](../verified/regalloc/README.md), which `SFAH_DIRECT_PROVE=1` turns on.

`build/profile/ilc.mibc` tells the stock compiler which branches and calls of our compiler are hot. It changes the speed of the compiler, never the programs it makes. `mise run direct:build -- profile <name>.ilc.rsp <library list>` records it again while compiling that program; do it after large changes to the code generator. The response file comes from a stock publish, the library list is the value of `SFAH_DIRECT_LINK`.

## Publishing without a linker

`dotnet publish -r linux-x64 -p:AfterMicrosoftNETSdkTargets=<repository>/direct/build/DirectLink.targets` uses this compiler for one build, and ILC writes the executable itself. clang is not needed. `-p:SfahDirect=false` returns the stock build. A project can also import that file.

What the direct link cannot do is refused with the reason: shared and static libraries as output, linker scripts, LTO objects, unknown linker arguments, targets other than Linux x64 with glibc. Debug information (`.dbg`) is not written.

`SFAH_DIRECT_SYMBOLS=1` adds function names for perf and gdb, `SFAH_DIRECT_TIMES=1` prints the time of each step, `SFAH_DIRECT_LINK_CACHE` is the folder of the prepared native part, or `off`.

`mise run direct:measure-phases` shows where a build spends its time: every phase with the cores it kept busy, and a perf profile by part of the compiler. `-- --busy --runs 1` prints it without storing anything.

`dotnet run --file direct/tests/link.cs` builds one program with both compilers and compares output, errors and exit codes. It also checks that the result does not depend on the number of threads or the state of the cache, and that refusals leave no file.

### Known difference: line numbers in stack traces

A frame names the line of the call. When a call is the last code of its line, the stock compiler can name the next line instead, because the runtime looks up the return address and the entry of the next line may start exactly there. This compiler can do the same, but not always at the same calls. A frame inside inlined code names the line of the outermost call, as in a stock build.

## Staying in memory

With `SFAH_DIRECT_RESIDENT=1` the first build leaves a process behind. The next start with the same arguments only passes the request to it: the process compares the assemblies with the versions it knows, compiles the methods that an edit touches and writes the executable again. It needs all three parts: `SFAH_DIRECT_JIT=1`, `ILC_DIRECT_GRAPH=1` and `SFAH_DIRECT_LINK`; otherwise it says what is missing and builds as usual. It does the same for builds that write maps or logs.

The result is byte for byte what a clean build makes from the same input. When that cannot be promised, the process ends, a new one builds from the start, and the reason is printed.

These edits are updated: changes inside method bodies, including texts, lambdas, async methods, iterators, generic and inlined methods, moved lines with the numbers in stack traces, in every assembly that does not come from a NuGet package. These need a full build: a new or removed type, method, field or attribute, a changed constant array, a method that begins to use code or types the program did not contain, or stops being the last to use them, a new warning, and any change of arguments, environment, packages or the compiler.

The compiler records which graph node read which method body and which node depends on which. After an edit it asks only the readers again and walks the recorded edges, so the set of nodes is that of a clean build. Two rules follow for all code in `compiler/`: an answer derived from a method body is not cached past the journal in `Resident.cs`, and a node does not change once it is computed.

`SFAH_DIRECT_RESIDENT_LOG=<file>` adds one line per start: `update` with milliseconds and the number of compiled methods, or `full` with the reason. The process ends after 15 minutes without a request, or after `SFAH_DIRECT_RESIDENT_IDLE` minutes. The check is in [tests](tests/README.md#edits).

## Trace of one method

`SFAH_DIRECT_TRACE=<folder>` makes the code generator write one JSON file per method it compiles: the IR after every stage, the register allocation, and the finished code with everything that was given to the GC, unwind and exception encoders. It is meant for checkers that share no code with the compiler. `SFAH_DIRECT_DUMP=text;text` selects the methods whose name contains one of the texts; without it every method is written. A method that is left to the other generator has no file.

The same input gives byte-identical files, whatever the number of threads. The file name is the readable start of the method name and 16 digits of the SHA-256 of its symbol. Nothing is recorded when the variable is not set. The files of a hello world take 170 MB, those of a small ASP.NET program 1.9 GB.

    dotnet run --file direct/tests/trace/trace.cs -- run <project>/obj/Release/net11.0/linux-x64/native/<name>.ilc.rsp

This compiles a program twice, compares the files, replays the allocation of every method from the files alone, and spoils one move per method to prove that the replay notices it. The response file is left there by a stock publish. `check`, `same` and `planted` do one of the steps on existing folders; `planted` also checks first, and compares the fields it meets with the description below.

    dotnet run --file direct/tests/trace/gc.cs -- planted <folder of traces>

This checks what the garbage collector is told. It assumes a collection at every place where a thread can be stopped: a reference that is not reported there is stale from then on, and to read or report it later is an error. It then hides one needed reference per method to prove that the check notices it. An integer made from a reference by unsafe code must not outlive the `fixed` that holds the object: if the method pins that object, but not at a place where the integer is still needed, that is an error too; while it is pinned the integer stays good. The difference of two addresses is a distance, and arithmetic on a pointer that does not point into the heap stays outside it: neither is affected by a collection. Such an integer in a place that is reported as an object is an error. What is left is listed as a doubt: an integer made from a reference that the method never pins, because the pin may be in a caller or the reference may point to the stack. In the class library most of these start from a `ref` field that is read from memory, such as the digits of a number being formatted.

    mise run direct:trace -- --all

This does both checks for every program of `direct:check`, one at a time: it compiles the program with the trace on, runs `trace.cs planted` and `gc.cs planted` on the files and deletes them. It takes `--filter` as `direct:check` does, and `--keep` keeps the files. A program is compiled from its IL only, the stock build is not needed.

### Conventions

- `format` is 1. Any change of meaning, or removal of a field, increases it; new fields may appear without that.
- A field that is absent is false, zero, empty or not applicable, except where the text below says otherwise. Fields that hold a location (`def`, `abi`, `ret`, `retHi`, `reg`, `frameRegister`) are written even when it is 0, which is rax; when they are absent there is no such location.
- A value is the number of the instruction that makes it, from 1. Numbers stay the same through all stages, but an instruction may be rewritten in place.
- A location is one number: 0 to 15 are rax, rcx, rdx, rbx, rsp, rbp, rsi, rdi, r8 to r15; 16 to 31 are xmm0 to xmm15; 32 and up are spill slots.
- A position is four times the index of the instruction in the linear order. An instruction reads at its position and writes at its position plus 2.
- Bytes are lower-case hexadecimal. Code offsets count from the start of the method.
- Types `ty`: Void, I32, I64, Ref (an object), ByRef, F32, F64, V128. Memory kinds `mem` add I8, U8, I16, U16; shorter integers are extended to I32 when read.

### Top level

| Field | Meaning |
|---|---|
| `format` | version of the format |
| `method`, `symbol` | full name of the method; its name for the linker |
| `regions` | exception regions, referred to by `try` and `handler` of a block |
| `stages` | the IR after every stage |
| `allocation` | registers, spill slots and moves |
| `code` | bytes, instructions, relocations, constants |
| `frame` | layout of the stack frame |
| `gc` | what the GC info encoder was given |
| `unwind` | what the unwind encoder produced, per body |
| `eh` | the exception clauses that ILC was given |

A region has `id`, `kind` (Catch, Filter, Finally, Fault), `handlerBlock`, `funclet`, for a filter `filterBlock` and `filterFunclet`, `enclosingTry` and `enclosingHandler` (-1 for none), `inFilter`, `sameTryAs` (the first region with the same try block) and `type` for a catch.

### Stages

A stage has a `name` and either `ir`, or `same` with the name of the earlier stage it is identical to. The order is:

| Name | After |
|---|---|
| `import` | IL is read, small methods are inlined; variables are still read and written by LdVar and StVar |
| `shape` | empty blocks are skipped, chains of blocks are joined, loops get an entry and a check at the end |
| `vars` | scalar variables became values with phis |
| `simplify` | the first round of simplification |
| `fields` | fields of local structures became values |
| `simplify0`, `simplify1`, `simplify2` | up to three further rounds; the last ones are absent when nothing was left to do |
| `loops` | after `simplify0`: invariant code left the loops; absent when there was none |
| `branches0`, `branches1` | after the round of the same number: jumps go past conditions that are already known, short forks became Select; absent when nothing changed |
| `cleanup` | dead instructions are gone, tail calls are chosen, checks of static constructors are opened in place |
| `lowering` | instructions have the shape of the machine; this is what the allocation refers to |

`ir.blocks` holds only reachable blocks, in reverse postorder; other blocks do not exist for later stages.

| Block field | Meaning |
|---|---|
| `id`, `preds`, `succ` | number, predecessors, successors; for Br the first successor is taken when the condition holds, for Switch the last one is the default |
| `try`, `handler` | innermost regions around the block, -1 for none |
| `funclet` | 0 is the method body, others are handlers |
| `entry`, `filter` | entry of a handler; the block belongs to a filter |
| `reloads` | entered other than by a jump, so no value is in a register |
| `ins` | instructions in order |

| Instruction field | Meaning |
|---|---|
| `id`, `op`, `ty` | number, operation as in `Op` of `Ir.cs`, type of the result |
| `a`, `b`, `c` | operands. For memory the address is `a + b * scale + imm`, `c` is the value stored. A field that is absent is no operand |
| `phi` | pairs of predecessor block and value |
| `var` | variable of LdVar, StVar (which takes its value from `c`) and LclAddr |
| `imm` | constant, offset or size. ConstF holds the bits of the number, 32 of them for F32. For Param it is the argument register: 0 to 5 in the order of the ABI, 100 and up for xmm |
| `scale`, `mem`, `cond`, `from` | index factor, kind of memory access, condition of Cmp, source type of a conversion to an integer |
| `form`, `sse`, `imm8`, `extra` | a vector or hardware instruction: how it takes its operands, which instruction it is, its immediate byte, a variant |
| `sub` | variant of the other operations: the rounding mode of FRound, zeroing of LocAlloc, 1 on a Fence that needs no instruction. On a Phi it has no effect |
| `sym`, `vec`, `type` | linker name, 16 bytes of a vector constant, structure that is copied or cleared |
| `flags` | Volatile, NonFaulting, Invariant, CheckedBarrier, Unused, Folded, NonNull, Unaligned, Stack, Aligned; the meaning is at `InsFlags` in `Ir.cs` |
| `call` | everything about a call, below |

An instruction with the flag Folded gives no code of its own. The instruction that uses it takes over its operands, and so on through a chain; folded constants and addresses have none.

`call` has `kind` (Direct; Indirect through the value `target`; IndirectMem through the memory at `target + disp`), `sym`, `method`, `helper`, `cell` (address of the interface dispatch cell, passed in r11), `args`, `stack` (bytes of stack arguments), `ret` (location of the result, absent when the call returns nothing), `tyHi` and `retHi` (type and location of the second half, which the instruction RetHi names), and the marks `noReturn`, `noGc` (not a safepoint), `pure`, `init` (runs a class constructor), `noSideEffects`, `newArray`, `jump` (a tail call that became a jump), `killAll` (no value survives in any register), `unmanaged` and `small` (the result is already extended from this kind). An argument has `value`, `ty`, `place` and `to`: for Gpr and Xmm the location, for Stack the offset from rsp, for StackCopy the offset to which `size` bytes at the address `value` are copied. `mem` narrows what is written to the stack. `type` describes the structure of a StackCopy.

`ir.vars` lists the variables: `id`, `ty`, `mem`, `type`, `inMemory` (lives in the frame), `pinned`, `writeThrough` (every write is repeated to the frame for a handler), `param`, `mustZero`, `incoming` with `frame` (a stack argument and its offset from rbp), `parent` and `offset` for a field of a structure. A `type` has `name`, `size` and the offsets of object references `refs` and `byrefs`.

### Allocation

`blocks` is the linear order: `id`, and `from` and `to`, the first position and the one after the last. `ins` has every instruction in that order:

| Field | Meaning |
|---|---|
| `id`, `pos` | instruction and position |
| `uses` | what it reads: `value`, `loc`; `reg`: it must be a register; `late`: it is read after the result is written and after the clobbers, so it must share no register with them. Folded operands are already replaced by theirs |
| `kill` | registers whose content is lost |
| `def`, `defPos` | where the result is and from which position. A value nobody needs has no `def`. RetHi is defined by its call, Param, CatchArg and Phi at the start of the block |
| `abi` | where the calling convention delivers a Param or CatchArg. The prologue moves it to `def` |

`moves` is a list of parallel copies: inside one, all sources are read before any target is written.

| `when` | Runs |
|---|---|
| `start` with `block` | on every edge into `block` whose source has more than one successor |
| `before` with `ins` | before the instruction, first |
| `edge` with `ins` | on the only edge out of the block, just before its last instruction `ins` |
| `after` with `ins` | after the instruction. For a Param or CatchArg the prologue or the handler entry does it |

An entry of `list` has `value`, `to`, `ty` and one source: `from`, a location, or `leaf`, the number of a constant that is made anew. For a phi, `value` is the phi and the source holds its argument for that edge. If the argument already is where the phi is expected there is no move. When both successors of a Br are the same block, its moves appear twice.

To replay: keep a map from location to value. Start with an empty map at block 0 and at blocks with `entry` or `reloads`; at other blocks keep what all incoming edges agree on. A block that ends with CatchRet passes nothing on. At the start of a block put its Phi, Param and CatchArg into their `def`. For each instruction do `before`, `edge`, check `uses`, remove `kill`, write `def` (a call also writes the `def` of its RetHi), do `after`. On each edge do `start` if it applies, then check that every phi finds its argument in its `def`. `direct/tests/trace/trace.cs` does this.

`storeAtDef` lists values that are written to their slot once, right after they are made; the write itself is in `moves`. `callee` is the callee-saved registers in use. `slots` gives for each spill slot its `loc`, its size in 8-byte `words` and its `offset` from rbp.

### Code

`code.bytes` is the code as it was given to ILC, before relocations are applied. `code.ins` covers it without gaps: `at`, `size`, `from`, and `ir`, the instruction it belongs to. A `lock` prefix belongs to the instruction after it.

| `from` | The machine instruction comes from |
|---|---|
| `prolog`, `epilog` | the frame of the method or of a handler |
| `param`, `catch` | arriving arguments, or the exception object, on the way to their `def` |
| `start`, `before`, `edge`, `after` | the moves of the same name; `ir` is the instruction they stand at, for `start` the first of the block |
| `ins` | the IR instruction `ir`, including the moves of arguments and results of a call |
| `throw` | the calls at the end of a body that raise the exceptions of its checks |
| `pad` | a nop that keeps a return address apart from a jump target |

`step`, if present, is the single copy that the machine instruction carries out: `from` or `leaf`, `to`, `ty`. A parallel copy becomes a sequence of these; a cycle goes through r11 or xmm15.

`code.relocs` has `at`, `kind` (Rel32 and others as in `RelocKind`), `sym`, `symOffset` (offset that the symbol itself adds), `cell` (the symbol is an indirection cell) and `addend`, the number stored in the code at that place. For Rel32 the final 4 bytes are `sym + symOffset + addend - (at + 4)`; the processor counts from the end of the instruction, so when an immediate follows the field the addend is smaller by its length.

`code.blocks` gives the offset `at` of each block. A block that only jumps on may be skipped by all jumps and then takes no space. `code.data` is the read-only data of the method: `sym`, `align`, `bytes`, the places of its `constants` (`at`, `size`), and `tables` for Switch: at offset `at` there is one 4-byte offset from the start of the method per entry of `targets`. The bytes of a table are among the constants too.

### Frame, GC, unwinding, exceptions

`frame`: `rbp` (a frame pointer is used), `dynamic` (localloc), `saved` registers in the order they are pushed, `size` (bytes subtracted from rsp after the pushes), `outgoing` (bytes for stack arguments at rsp), `funcletSize`, `incoming` (bytes of stack arguments received), `zeroFrom` and `zeroTo` (range that the prologue clears), `vars` with their `offset`, and `gcVars`, the variables in the frame that hold references. All offsets are from rbp.

`gc` is read from the encoder just before it encodes, so it shows exactly what it was given: `frameRegister`, `reversePInvokeSlot` (offset of the frame of a reverse P/Invoke from the frame register, or from rsp without one; absent if there is none), `onlyLeaf`, and `slots`. A slot is a register `reg`, or `offset` from `base`, with `interior`, `pinned` and `untracked` (reported at every point). A method has either `safePoints`, each with the return address `at` and the numbers of the `live` slots, or `ranges` in which the method can be interrupted anywhere, with `changes`: from `at` on the `slot` is `live` or not. All three lists are always present; those of the other kind are empty. If one slot changes twice at one place, the entry given last counts. `bytes` is the encoded result.

`unwind` has one entry per body, in code order: `funclet`, `kind` (method, reversePInvoke, handler, filter), `from`, `to`, and `ops` decoded from the bytes that ILC gets: `after` is the offset in the body from which the operation holds, `op` is adjustCfa (the distance to the caller's frame grows by `value` bytes), cfaRegister (from here the distance is counted from `reg` and no longer from rsp), or saved (`reg` was pushed at the current end of the frame).

`eh` is the list that ILC gets, in its order: `kind`, `sameTry`, `tryFrom`, `tryTo`, `handlerFrom`, `handlerTo`, `filterFrom` for a filter and `type` for a catch.

### Every field

The fields of each object, by its path from the top (`.`); an array stands for its elements. The check of all programs fails when a file has a field that is not here, or when a field listed here is not explained above.

```fields
. format method symbol regions stages allocation code frame gc unwind eh
regions id kind handlerBlock funclet filterBlock filterFunclet enclosingTry enclosingHandler inFilter sameTryAs type
stages name ir same
stages.ir blocks vars
stages.ir.blocks id preds succ try handler funclet entry filter reloads ins
stages.ir.blocks.ins id op ty a b c phi var mem cond from form sse imm8 extra sub scale imm vec type sym flags call
stages.ir.blocks.ins.type name size refs byrefs
stages.ir.blocks.ins.call kind sym method helper cell target disp args stack ret tyHi retHi noReturn noGc pure init noSideEffects newArray jump killAll unmanaged small
stages.ir.blocks.ins.call.args value ty place to mem size type
stages.ir.blocks.ins.call.args.type name size refs byrefs
stages.ir.vars id ty mem type inMemory pinned writeThrough param mustZero incoming frame parent offset
stages.ir.vars.type name size refs byrefs
allocation blocks ins moves storeAtDef callee slots
allocation.blocks id from to
allocation.ins id pos uses kill def defPos abi
allocation.ins.uses value loc reg late
allocation.moves when block ins list
allocation.moves.list value from leaf to ty
allocation.storeAtDef value slot
allocation.slots loc words offset
code bytes ins relocs blocks data
code.ins at size from ir step
code.ins.step from leaf to ty
code.relocs at kind sym symOffset cell addend
code.blocks id at
code.data sym align bytes constants tables
code.data.constants at size
code.data.tables at targets
frame rbp dynamic saved size outgoing funcletSize incoming zeroFrom zeroTo vars gcVars
frame.vars id offset
gc frameRegister reversePInvokeSlot onlyLeaf slots safePoints ranges changes bytes
gc.slots reg offset base interior pinned untracked
gc.safePoints at live
gc.ranges from to
gc.changes at slot live
unwind funclet kind from to ops
unwind.ops after op value reg
eh kind sameTry tryFrom tryTo handlerFrom handlerTo filterFrom type
```

### Example

The method `ClassConstructorRunner.CheckStaticClassConstructionReturnGCStaticBase` of a hello world calls a function with its first argument and returns the second one. This is its file with line breaks added, long names, the identical stages and the ends of lists cut (`…`).

```json
{"format":1,
 "method":"[S.P.CoreLib]System.Runtime.CompilerServices.ClassConstructorRunner.CheckStatic…(StaticClassConstructionContext*,object)",
 "symbol":"S_P_CoreLib_…_CheckStaticClassConstructionReturnGCStaticBase",
 "regions":[],
 "stages":[
  {"name":"import","ir":{"blocks":[
   {"id":0,"preds":[],"succ":[1],"try":-1,"handler":-1,"funclet":0,"ins":[
    {"id":1,"op":"Param","ty":"I64","imm":0},
    {"id":2,"op":"Param","ty":"Ref","imm":1},
    {"id":3,"op":"Jump","ty":"Void"}]},
   {"id":1,"preds":[0],"succ":[],"try":-1,"handler":-1,"funclet":0,"ins":[
    {"id":4,"op":"Call","ty":"Void","call":{"kind":"Direct","sym":"…_EnsureClassConstructorRun","method":"…","args":[{"value":1,"ty":"I64","place":"Gpr","to":7}]}},
    {"id":5,"op":"Ret","ty":"Void","a":2}]}],
   "vars":[]}},
  {"name":"shape","ir":{"blocks":[
   {"id":0,"preds":[],"succ":[],"try":-1,"handler":-1,"funclet":0,"ins":[ …1, 2, 4 and 5 as above ]}],
   "vars":[]}},
  {"name":"vars","same":"shape"}, …
  {"name":"lowering","same":"shape"}],
 "allocation":{
  "blocks":[{"id":0,"from":0,"to":16}],
  "ins":[
   {"id":1,"pos":0,"def":7,"defPos":0,"abi":7},
   {"id":2,"pos":4,"def":3,"defPos":0,"abi":6},
   {"id":4,"pos":8,"uses":[{"value":1,"loc":7}],"kill":[0,1,2,6,7,8,9,10,16,…,30]},
   {"id":5,"pos":12,"uses":[{"value":2,"loc":3}]}],
  "moves":[],"storeAtDef":[],"callee":[3],"slots":[]},
 "code":{
  "bytes":"55488bec534883ec08488bdee800000000488bc34883c4085b5dc3",
  "ins":[
   {"at":0,"size":1,"from":"prolog"}, …
   {"at":9,"size":3,"from":"param","step":{"from":6,"to":3,"ty":"Ref"}},
   {"at":12,"size":5,"from":"ins","ir":4},
   {"at":17,"size":3,"from":"ins","ir":5,"step":{"from":3,"to":0,"ty":"Ref"}},
   {"at":20,"size":4,"from":"epilog","ir":5}, …],
  "relocs":[{"at":13,"kind":"Rel32","sym":"…_EnsureClassConstructorRun","addend":0}],
  "blocks":[{"id":0,"at":12}]},
 "frame":{"rbp":true,"saved":[3],"size":8,"outgoing":0,"funcletSize":8,"incoming":0,"vars":[]},
 "gc":{"frameRegister":5,"onlyLeaf":false,"slots":[{"reg":3}],"safePoints":[{"at":17,"live":[0]}],"ranges":[],"changes":[],"bytes":"6e481c83"},
 "unwind":[{"funclet":0,"kind":"method","from":0,"to":27,"ops":[
  {"after":1,"op":"adjustCfa","value":8},{"after":1,"op":"saved","reg":5},
  {"after":5,"op":"adjustCfa","value":8},{"after":5,"op":"saved","reg":3},
  {"after":9,"op":"adjustCfa","value":8}]}],
 "eh":[]}
```

Value 2 arrives in rsi (6), is kept in rbx (3) over the call, which destroys rsi, and is copied to rax (0) at the end. It is an object, so slot 0 of the GC information, rbx, is live at the return address 17.
