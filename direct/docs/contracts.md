# What the NativeAOT runtime demands from generated code (linux-x64)

For .NET 11.0.0, commit 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f. Paths are relative to `src/runtime/src/coreclr` of dotnet/dotnet; `jit/`, `nativeaot/Runtime` = `rt/`, `tools/aot/ILCompiler.RyuJit/JitInterface/CorInfoImpl.RyuJit.cs` = `CorInfoImpl.RyuJit.cs`. "Must" means that the runtime breaks otherwise. "RyuJIT does" means a choice that can be changed.

## The rules that are easiest to miss

1. A method with exception handling must be fully interruptible and must use an RBP frame. When a hardware fault hits a frame that has only call-site GC info, the runtime reports nothing for this frame, not even untracked slots, although a handler may still need them (`jit/codegencommon.cpp:39-62`, decoder: `vm/gcinfodecoder.cpp:783-812`, `rt/unix/UnixNativeCodeManager.cpp:1546`).
2. A method with a loop that does not pass through a GC safe point must be fully interruptible too, or contain polls. RyuJIT never inserts polls for loops on x64 (`jit/flowgraph.cpp:4150-4180`).
3. Epilogs have no unwind info. They are recognised by their bytes; only the shapes in "Epilog" are allowed.
4. A register-indirect tail call must be `48 FF /4` (with REX.W). Every other indirect jump (switch) must not have REX.W.
5. The GC info at a return address must be right however control reaches this address. If a branch can target the instruction after a call with a different live set, a `nop` goes in between; after a call that does not return, an `int3` if the next instruction belongs to another block or region (`jit/emit.cpp:2851-2880`).
6. The interface dispatch call is `lea r11,[rip+cell]; call RhpInterfaceDispatch`, a direct call. The cell no longer starts with a code pointer: `call [r11]` is wrong here.
7. Async methods are real (901 + 853 methods in the frameworks, see the last section) and their calls return a third value in RCX, a GC reference.

## Registers

| Use | Registers |
| --- | --- |
| Integer arguments | rdi, rsi, rdx, rcx, r8, r9 |
| Float and vector arguments | xmm0-xmm7 |
| Return | rax, rdx; xmm0, xmm1 |
| Async continuation, argument | the next integer argument register, see "Hidden arguments" |
| Async continuation, return | rcx |
| Callee-saved | rbx, rbp, r12-r15; no xmm, no mask register |
| Interface dispatch cell | r11 |
| Secret stub parameter | r10 |

RSP is 16-byte aligned at every call. The frame size is fixed, outgoing stack arguments are stored at [rsp+0..] (no pushes in the body). The caller does not reserve home space. RyuJIT does not use the red zone; do not use it either, the runtime helpers do (RhpInterfaceDispatch). `jit/targetamd64.h`.

## Prolog

The unwinder reads the CFI in the FrameInfo blob, so the state must be right at each instruction of the prolog (a suspension signal can hit there). CFI covers the prolog only.

RyuJIT's order (`jit/codegencommon.cpp:5213-6060`):

```
push rbp                      ; if there is a frame pointer
push r15, r14, r13, r12, rbx  ; those that are used, in this order
sub  rsp, N                   ; N = 8: push rax. N >= 0x1000: see stack probes
vzeroupper                    ; if 256-bit code meets calls that need it
lea  rbp, [rsp + d]           ; rbp = address of the saved rbp
zero the GC slots             ; everything reported as untracked, and tracked slots that may be live before the first store
store the generic context, store the incoming arguments
```

- RBP is unwound through its CFI save slot. The CFA stays RSP-based, unless the method uses localloc; then `lea rbp` is also reported (DEF_CFA_REGISTER).
- The runtime reads the frame pointer from RBP for every method with EH info and for each funclet (`UnixNativeCodeManager::GetFramePointer`). The value identifies the function: it must be the same in the body and in all its funclets, and differ from other activations.
- A method with an inline P/Invoke needs an RBP frame, and it must save all callee-saved registers. The transition frame records only RIP, RBP and RSP, so RBP must never hold a GC reference and no GC reference may be live in a callee-saved register during the native call (`CorInfoImpl.RyuJit.cs:2037`, `rt/StackFrameIterator.cpp`).
- In a fully interruptible method the "prolog" that is excluded from the interruptible range extends to the end of argument homing.
- A prolog with CFI must be shorter than 256 bytes (`CodeOffset` is one byte).

### Stack probes

Frames of 0x1000 bytes and more: `lea r11,[rsp-N]; call RhpStackProbe; mov rsp,r11`. The helper keeps all registers, including r11. Smaller frames need no probe. Localloc must touch each page in order while RSP moves down (`jit/codegenxarch.cpp`, genLclHeap); constant sizes below one page need one touch before the move if the outgoing area is not empty. After localloc the block starts above the outgoing area, which moves down with RSP. Overflow is a fatal error in NativeAOT, not an exception.

## Epilog

`TrailingEpilogueInstructionsCount`, `rt/unix/UnixNativeCodeManager.cpp:878`. From the interrupted instruction it scans: any number of `pop r64`, then `ret`, or `jmp rel8/rel32` to an address outside of this body or funclet, or `jmp [rip+d]` (FF 25), or `48 FF /4`. Such a position counts as "in the epilog": the return address is then at rsp + 8*(number of pops left). Everything else is unwound by the CFI.

So the required shape is

```
vzeroupper                    ; if needed, before the rsp change
add rsp, N   |  lea rsp,[rbp-x] ; the second form after localloc
pop ...                       ; the exact reverse of the pushes
ret | jmp target | jmp [rip+d] | rex.w jmp reg | rex.w jmp [mem]
```

- After `add rsp`, only pops and the final jump may follow. No other instruction: neither the CFI nor the scan would describe that point.
- A plain body must not contain `pop` or a `jmp` out of its own range at a point where the frame still stands. In particular the main body must not jump into a funclet or the reverse.
- Epilogs must be excluded from interruptible ranges.
- `leave` is not recognised.

## Suspension and return address hijacking

`rt/thread.cpp`, `HijackCallback` and `HijackReturnAddressWorker`. A thread stopped in managed code is suspended on the spot when the IP is inside an interruptible range or exactly at a recorded safe point. Otherwise the return address of the interrupted frame is replaced by `RhpGcProbeHijack`.

- The hijack hits the caller at its return address, with the callee's return registers still holding the values. The caller frame is then walked as the active frame, so its scratch registers are reported. Therefore the GC info of the call must list rax and rdx as live (reference or interior) if they return a GC pointer, and rcx for async calls. This is why return registers belong in the live set of the call site (`jit/emitxarch.cpp:18360-18395`).
- Only rax, rcx, rdx, rsi, rdi, r8, r9 and xmm0-7 are saved around the probe; nothing else may be assumed live there (all other scratch registers are dead after a call anyway).
- Funclets and methods with a reverse P/Invoke frame are not hijacked. They still get suspended at their own safe points.
- The slot must be at callerSP - 8. Return addresses must not be copied or compared.

## GC info

The format is that of `gcinfo/gcinfoencoder.cpp`; NativeAOT adds no header of its own (ILC writes the LSDA around it).

Partially interruptible (default without EH and without poll-free loops):

- Each call that is a safe point is recorded at its return address (offset of the next instruction).
- Live set of a call: callee-saved registers and frame slots whose value is used after the call, plus the return registers above. Not the arguments: what is only an argument belongs to the callee. A slot whose last use is the call itself is dead at the call.
- Scratch registers are ignored for frames that are not the active one, and so are RSP-relative slots inside the outgoing area.
- Calls that are not safe points and must not be recorded (RyuJIT: `HelperCallProperties`, `jit/utils.cpp:1650-1760`): write barriers, RhpReversePInvoke, RhpStackProbe, FailFast, `__tls_get_addr`, the no-cctor static base helpers. The call of a finally funclet is not recorded either, see below. Everything else is a safe point, also calls that only throw.

Fully interruptible:

- The live set has to be exact at every instruction boundary of the ranges: a register becomes live after the instruction that writes it and dies after its last reader. All scratch registers count. GC pointers stored to the outgoing area are reported from the store until the call.
- No call sites are recorded; the encoder does not support both kinds in one method. The state at a return address comes from the transitions.
- Ranges: end of prolog to end of code, without the epilogs, the prologs of funclets and the no-GC regions. RyuJIT excludes a region with "disable GC" for: the call to a finally plus the following jump, and copies of structs with GC pointers in several unprotected steps.

Slots:

- Registers, or stack slots relative to RSP (1) or RBP (2). RyuJIT uses RBP-relative slots when there is an RBP frame. Funclets have another RSP, so in a method with EH all slots must be RBP-relative.
- Flags: interior (byref), pinned, untracked. Pinned locals, address-exposed GC locals, GC fields of structs on the frame, incoming stack arguments, GC spill temps are untracked in RyuJIT: reported always, so they must be zeroed in the prolog and always hold null or a valid pointer. Untracked slots are not reported in a filter funclet.
- A tracked slot that is live into a filter is reported a second time as pinned for the filter range (`gcMarkFilterVarsPinned`), because the filter runs while the frames below still exist and both report it.
- An interior pointer may point anywhere inside the object or outside the heap, but not one past the end of the object. A reference (not interior) must be null or an object start.
- With funclets `wantsReportOnlyLeaf` is set. The NativeAOT stack walk always behaves so: once a funclet has been reported, the frames of its parent function are skipped (`rt/StackFrameIterator.cpp:893-950,1885-1935`). The live set inside a funclet must therefore include everything that the parent needs after the funclet or in other handlers. A parent's reference in a callee-saved register is not reported while a funclet runs: values live across a try must be in frame slots.

Generic context: RyuJIT stores it in the frame and reports the slot (kind THIS, MethodDesc or MethodTable) when the context was used in a lookup, or when `CORINFO_GENERICS_CTXT_KEEP_ALIVE` is set (`jit/compiler.hpp:2636-2720`). ILC never sets that flag, and nativeaot/Runtime never reads the slot. The clause type of a catch is a fixed relocation in the EH info. So nothing depends on it for correctness, except that a context of kind THIS is an object and needs normal liveness like every reference.

GC polls: only after unmanaged calls with `SuppressGCTransition` and for `Thread.FastPollGC`: `cmp dword [RhpTrapThreads],0; jne` + call of `RhpGcPoll`, or simply the call (`jit/flowgraph.cpp:60-250`; the variable comes from getAddrOfCaptureThreadGlobal).

## Exception handling

### Funclets

Handlers and filters are separate functions behind the main body, each with its own FrameInfo (root 0, handler flag 1, filter flag 2). The root range ends where the first funclet starts. `jit/codegenxarch.cpp:10870-11030`, `rt/amd64/ExceptionHandling.S`.

| | In | Out |
| --- | --- | --- |
| catch | rdi = exception, rbp = frame | rax = address to continue at |
| filter | rdi = exception, rbp = frame | eax = 0 or 1 |
| finally, fault | rbp = frame | nothing |

- There is no PSPSym and no establisher argument. The caller sets RBP, the funclet uses it as it is. The funclet prolog is `sub rsp, 8 + outgoing` (aligned), its epilog `add rsp; ret`. RyuJIT saves no callee-saved register in a funclet.
- For catch, finally and fault the runtime loads rbx, rbp, r12-r15 with the values that they had in the frame, and takes them back after the funclet. After a catch, RSP is restored by the runtime and control jumps to rax with the callee-saved registers as the funclet left them.
- For a filter only RBP is right, the other registers belong to the runtime (first pass). So nothing but the frame may be read in a filter. The same holds in practice for all handlers: at a throwing call, registers have whatever value they had there. RyuJIT keeps each local that is live into a handler in the frame and writes it at each definition (EH write-thru). In the continuation it reloads from the frame.
- rbx and r12-r15 may be used freely inside the funclet only because the parent saves them in its prolog: the parent must save every callee-saved register that any of its funclets changes.
- Leaving a try without exception: the main body calls the finally funclet directly, `call finally; jmp continuation`, or `call finally; nop` if the continuation is next. The instruction after the call must be inside the call's own region (not in the try that the finally protects, or the clause would be found again). If the finally never returns: `call; int3`. `jit/codegenxarch.cpp:139`.
- `leave` out of a catch: the funclet returns the address; if finally clauses lie between, it returns the address of the call-finally block.
- Nested functions: a funclet that calls a nested finally funclet passes RBP through unchanged.

Throw: `mov rdi, ex; call RhpThrowEx`, rethrow: `call RhpRethrow` without arguments, only valid in a catch funclet. `RhpThrowExact` keeps the existing stack trace (used on async resumption). Follow each by `int3` if the next byte belongs to something else.

### Hardware faults

A fault on an address below 4096 in managed code becomes NullReferenceException, other access violations kill the process (`rt/EHHelpers.cpp:359-440`). The EE tells `maxUncheckedOffsetForNullObject` = 2047: a field access with an offset up to that needs no explicit check. The faulting address is searched in the clauses as it is, a return address with -1. Division by zero comes from the fault of `idiv`; `Int.MinValue / -1` also traps and RyuJIT reports OverflowException through the runtime's decoding of the operands.

A fault on the access of `[rdi]` in a write barrier, in the checked Xchg and CmpXchg helpers, in RhpInterfaceDispatch and in RhpDispatchResolve is moved to the caller: the return address of the call is used as the fault address. No other helper has this service (`rt/EHHelpers.cpp:262-345`).

Because each access can throw, everything that a handler or a caller may observe must have been done in IL order before the access.

### Clauses

`setEHinfo` receives CORINFO_EH_CLAUSE (`jit/codegencommon.cpp:2730-2830`):

- TryOffset, TryLength (holds the END offset, not a length), HandlerOffset, HandlerLength (END offset), ClassTokenOrOffset = type token of the IL, or the filter's start offset.
- Flags: 0 typed, 1 filter, 2 finally, 4 fault, SAMETRY for the second and later catch clause of the same try.
- Order: inner before outer; clauses of one try in IL order and adjacent (RyuJIT sorts by try region, `jit/flowgraph.cpp:3165-3240`). Funclets are laid out in the same order; a filter funclet stands directly before its handler.
- When two different try blocks have the same offsets and SAMETRY is not set, ILC writes a separator clause (`EncodeEHInfo`, `CorInfoImpl.RyuJit.cs:882`). Finally and fault are the same kind in the output.
- A try region must be contiguous in the native code. Code moved out of it (cold blocks) needs clauses of its own, duplicates of the same clause are allowed.
- RyuJIT does not filter empty regions here; a region that has become empty is removed earlier. Do not report one.

## Unwind blob

`FrameInfo.BlobData` is an array of 8-byte CFI_CODE: `byte CodeOffset, byte CfiOpCode, short DwarfReg, int Offset`. CodeOffset is the offset after the instruction, from the start of this body or funclet.

| Instruction | Codes (opcode, dwarf register, offset) |
| --- | --- |
| push of a callee-saved register | ADJUST_CFA_OFFSET(0) -1, 8; REL_OFFSET(2) reg, 0 |
| `push rax` as allocation | ADJUST_CFA_OFFSET -1, 8 |
| `sub rsp,N` | ADJUST_CFA_OFFSET -1, N |
| `lea rbp,[rsp+d]` with localloc | DEF_CFA_REGISTER(1) 6, 0; ADJUST_CFA_OFFSET -1, -d if d != 0 |

DWARF numbers: rax 0, rdx 1, rcx 2, rbx 3, rsi 4, rdi 5, rbp 6, rsp 7, r8-r15 8-15. `jit/unwind.cpp`, `jit/unwindamd64.cpp`.

## Calls

### Hidden arguments

Order: `this`, return buffer, generic context, async continuation, varargs cookie, then the IL arguments (`jit/lclvars.cpp`, lvaInitArgs). Each takes the next integer register.

The special register arguments (r11 for a dispatch cell, r10) are extra.

### Structs

`tools/Common/JitInterface/SystemVStructClassificator.cs` decides; call `getSystemVAmd64PassStructInRegisterDescriptor` and follow it:

- up to 16 bytes in one or two eightbytes, each integer or SSE. If not all its eightbytes fit in the remaining registers, the whole struct goes to the stack and later smaller arguments may still use the registers. There are no implicit byrefs on SysV: larger structs are copied by value into the outgoing area.
- `Vector64/128/256/512<T>`, `Vector<T>`, `Int128`, `UInt128` are never in registers in managed signatures: by value on the stack as arguments (8-byte aligned slots only), return buffer as a result. Vector2, Vector3, Vector4 are ordinary structs of floats (xmm0 + xmm1).
- A field that is not naturally aligned excludes the struct from registers.
- Return: same classification; integer eightbytes take rax, rdx and SSE eightbytes xmm0, xmm1, each in its own sequence. Larger ones use the return buffer; the callee returns its address in rax.
- The return buffer must point to the stack (`jit/importer.cpp:1025-1050`). The callee writes it without write barriers. For a heap target the caller uses a temporary and copies.
- Values smaller than 4 bytes: RyuJIT's callers extend arguments to 32 bits, but its callees do not rely on it: small parameters are extended when loaded (lvNormalizeOnLoad, `jit/compiler.h:1123`). The callee extends return values to 32 bits (`jit/morph.cpp:7470`) and managed callers rely on that; results of unmanaged calls have to be extended by the caller. Do all of it.

### Virtual, interface, delegate

- Virtual: `mov rax,[rdi]; call [rax+slot]`. The first load is the null check.
- Interface: `lea r11,[cell]; call RhpInterfaceDispatch` (`jit/lower.cpp:7527-7560`, `rt/amd64/DispatchResolve.S`). In shared code the cell address comes from the dictionary into r11. All argument registers survive the lookup, rax and r10 do not. `RhpDispatchResolve(rdi = object, rsi = cell)` returns the target in rax, for ldvirtftn.
- Delegate: target object at +16, code pointer at +24: `mov rax, rdi; mov rdi,[rdi+16]; call [rax+24]`.
- Function pointers: with a generic context they are fat pointers: value | 2, pointing to {code, context}. `calli` in managed code must test this bit; ILC rewrites it in IL or through getCallInfo, I did not follow which case is left to the JIT.
- Tail calls: a fast tail call is allowed only if the callee's stack arguments fit in the caller's incoming area, no address of a local is passed, no localloc, no pinned local, and no reverse P/Invoke frame. An explicit `tail.` that does not fit becomes a normal call: ILC's getTailCallHelpers returns false (`CorInfoImpl.cs:4230`). `canTailCall` refuses implicit tail calls from the entry point and from NoInlining methods. Full list of refusals: fgCanFastTailCall, `jit/morph.cpp`. Null check of `this` in a tail call: `cmp [rdi], edi` before the epilog.

### Write barriers and other helpers with their own convention

| Helper | In | Changes |
| --- | --- | --- |
| RhpAssignRef | rdi = address, rsi = object; target surely in the heap | rdi, r10, r11 in the asm; assume all integer scratch registers; keeps xmm |
| RhpCheckedAssignRef | the same, target may be on the stack | the same |
| RhpCheckedXchg, RhpCheckedLockCmpXchg | rdi, rsi (, rdx = comparand), result rax | integer scratch |
| RhpStackProbe | r11 | nothing |
| RhpGcPoll | none | scratch |
| RhpNewFast and others from `getNewHelper` | rdi = MethodTable | scratch, result rax |

There is no byref-assign helper (movs-like) in .NET 11. Struct copies with GC pointers to the heap: a checked or unchecked barrier for each pointer, or `CORINFO_HELP_BULK_WRITEBARRIER` for the whole. Copies must move pointers in units of 8 bytes, never byte-wise; `rep movsb` and overlapping unaligned vectors are not allowed for them. The helper names are in `tools/aot/ILCompiler.Compiler/Compiler/JitHelper.cs`; ask through `getHelperFtn`.

### P/Invoke

ILC sets USE_PINVOKE_HELPERS. A direct unmanaged call in the method (not in a stub, `pInvokeMarshalingRequired` = false):

```
lea rdi,[frame]    ; 40 bytes: RIP, RBP, thread, flags, RSP
call RhpPInvoke    ; a safe point; the call's own return address goes in the frame
load arguments     ; no GC reference live in a callee-saved register, RBP frame
call target        ; not recorded with GC pointers that matter: the frame is walked at RhpPInvoke's return address
save the result
lea rdi,[frame]
call RhpPInvokeReturn
```

The live set at the return address of RhpPInvoke must therefore cover the whole native call (`rt/amd64/PInvoke.S`). RyuJIT keeps this by making the values live across both. AL holds the number of vector registers for varargs callees. The thunk for `SuppressGCTransition` is the plain call followed by a GC poll.

### Reverse P/Invoke (UnmanagedCallersOnly)

A 16-byte frame slot; first action after the prolog: `lea rdi,[slot]; call RhpReversePInvoke`, and before the single epilog `call RhpReversePInvokeReturn` with the same argument (save the result around it, incoming argument registers around the first). The slot goes in the GC info (relative to RBP, or RSP without a frame). The LSDA flag `FrameInfoFlags.ReversePInvoke` of the main body is set in `allocUnwindInfo`, so a generator that builds frame records itself has to set it. `jit/flowgraph.cpp`, fgAddReversePInvokeEnterExit. No GC may see the frame before the enter call, so the call is not a safe point. No tail calls, all returns go through one place.

### Thread statics

The general-dynamic TLS sequence has fixed bytes for the linker: `data16 lea rdi,[rip+x@tlsgd]; data16 data16 rex.w call __tls_get_addr`. No safe point. ILC mostly calls `getThreadStaticInfo_NativeAOT` for the inline form.

### Security cookie

RyuJIT adds it for `localloc` and unsafe buffers, value from the extern variable `__security_cookie` through getGSCookie, checked before the epilog, failure `RhpFallbackFailFast`. The program behaves the same without it, except when a buffer overrun occurs. The GC info does not need it.

### Varargs

Managed varargs do not exist on Unix; ILC throws for them. Native varargs only need AL.

## Switches

RyuJIT stores 32-bit offsets from the function start in read-only data: `mov eax,[table+idx*4]; lea rcx,[func]; add rax,rcx; jmp rax`. The jump has no REX.W, except the B bit for r8-r15.

## Instruction sets

ILC passes the set in getJitFlags: x64 V2 (SSE4.2, POPCNT) as a baseline plus "optimistic" sets that need a run-time check. `vzeroupper` before calls to native code or user code when upper halves may be dirty, `jit/codegenxarch.cpp:5860-5885`; it is only a speed matter.

## Runtime async

Counted with System.Reflection.Metadata, methods with the 0x2000 flag of MethodImplAttributes:

| Pack 11.0.0 | Async methods | All methods | Classic state machine types |
| --- | ---: | ---: | ---: |
| Microsoft.NETCore.App.Runtime.linux-x64 | 901 | 143,644 | 292 |
| Microsoft.AspNetCore.App.Runtime.linux-x64 | 853 | 55,565 | 299 |
| Microsoft.NETCore.App.Runtime.NativeAOT.linux-x64 | 901 | 148,497 | 292 |

Most: System.Private.Xml 310, System.Net.Http 119, System.Private.CoreLib 101, System.IO.Compression 82; Identity 104, Mvc.Core 87, Kestrel.Core 83, Components.Server 80, Http.Extensions 41. The classic state machines that remain are mostly async iterators. Runtime async is therefore needed for Kestrel and HttpClient and cannot be left out. ILC calls the method body with the flag CORJIT_FLAG_ASYNC; the Task-returning variant is an IL thunk that ILC generates.

### Protocol

- Argument: a hidden continuation (object, null on a normal call).
- Return: the normal result in rax/rdx/xmm and rcx = null; or suspended: rcx = continuation, result registers undefined (RyuJIT zeroes those of GC type because the caller reports them). `jit/codegencommon.cpp:7490-7570`.
- Each async call returns rcx, so the caller must test it: `test rcx,rcx; jne suspend`. A signature is async if `callConv & 0x100`.
- After resumption the method is called again with the continuation as the hidden argument and garbage for all others (zero for `this` and the context). The method reads the state number and jumps to the resumption code. Nothing but the continuation may be used on this path.

### Transformation (`jit/async.cpp`)

Entry: `if (continuation != null) switch (continuation.State)`, before anything else in the body.

At a suspension point N, after the call:

1. `new = AllocContinuation(returned rcx, continuation type)`: helper CORINFO_HELP_ALLOC_CONTINUATION, it also links `returned.Next = new`. If this activation was itself resumed, RyuJIT reuses the old continuation object; this is an optimisation, but see the note on ExecutionContext below.
2. `new.ResumeInfo = &info[N]`, `new.State = N`, `new.Flags = flags`.
3. Store all live locals in the data area, with write barriers. IL evaluation stack entries that are live across the call count as locals. Byrefs and byref-like values cannot be live here (IL rule). A local holding the generic context is saved too.
4. Context handling, see below.
5. Return with rcx = new.

Resumption N: load the locals from the continuation; set `resumed = 1`; if the call is in a try region, load the exception, clear the field, and throw it with `RhpThrowExact` from a place inside the try region; load the result from the data area and clear its GC fields; continue after the call.

Object layout after the method table: Next (8), ResumeInfo (16), Flags (24, int), State (28, int), data (32). Offsets by getAsyncInfo field handles. The data area, in RyuJIT's order: ExecutionContext, continuation context, exception, result (8-aligned), other members, KeepAlive, locals (references first). The class comes from `getContinuationType(size, GC bitmap)`; ILC creates one type for each bitmap.

Flags (`inc/corinfo.h:1780-1815`): bit 0 continue on thread pool, 1 captured SynchronizationContext, 2 captured TaskScheduler, 3 ValueTask adapted to Task; then index = 1 + dataOffset/8, 0 = absent: ExecutionContext bits 4-5, continuation context bits 6-7, exception bits 8-10, result bits 11-31. The small index widths are why these fields stand first.

ResumeInfo is an array in read-only data of {resumption stub entry (`getAsyncResumptionStub`), diagnostic IP}. The stub is ILC's IL; the JIT has to support its intrinsics `SetNextCallAsyncContinuation`, `SetNextCallGenericContext`, `AsyncCallContinuation`, and in CoreLib `AsyncSuspend`, `TailAwait`.

### Contexts

With `CORINFO_ASYNC_SAVE_CONTEXTS` (normal async methods, not thunks), helpers from `getAsyncInfo`:

- Start: `CaptureContexts(out thread, out execCtx, out syncCtx)`, `resumed = 0`. These four are only used on the synchronous path and need not be saved in the continuation, except that `resumed` becomes 1 on resumption.
- Normal return: `RestoreContexts(resumed, thread, execCtx, syncCtx)`. The same call in a fault clause around the whole body, the outermost one. So each such method has EH and is fully interruptible with an RBP frame, unless the clause can be proven dead.
- Suspension: `FinishSuspensionWithContinuationContext(ref contContext, ref flags, ref execCtxField, resumed, execCtx, syncCtx)` for an await that continues on the captured context, `FinishSuspensionNoContinuationContext(ref execCtxField, resumed, execCtx, syncCtx)` otherwise. The helper compares with the old value of the field, so a fresh object must be zeroed (it is).
- Calls without contexts (thunks): only the continuation context, if requested, through `CaptureContinuationContext`.

What kind of await it is: the IL pattern `call X; [ldc.i4.0/1; call ConfigureAwait]; call AsyncHelpers.Await` is resolved by the importer to a direct call of the async variant of X (`impMatchTaskAwaitPattern`, `jit/importer.cpp`), with ContinueOnCapturedContext or ContinueOnThreadPool. The fallback, a call of `AsyncHelpers.Await(Task)` as an async call without special handling, is correct, only slower. `AwaitAwaiter`, `UnsafeAwaitAwaiter` and the suspend helpers always suspend.

The first version can leave out: reuse of continuations, tail awaits, merging of equal suspension points, inlining of async methods, reportAsyncDebugInfo.

### What the direct generator does

`Importer.Async.cs` makes the transformation while it reads IL, before SSA; the later steps only know that a call can return a continuation in rcx (`RetHi` with Imm = 1) and that `Ret` can carry one. `CorInfoImpl.Async.cs` asks ILC for the types, helpers and the ResumeInfo table. The code follows the protocol above, with these differences from RyuJIT:

- Every suspension allocates a new continuation; the old object is not reused.
- The layout of the data area is chosen for each suspension point, not once for the method.
- An async method never jumps to its last call (`TailCalls.cs`): it has to return its own rcx. A tail await calls, then returns the callee's continuation.
- Async methods are not inlined, and no async debug information is reported.
- Byref locals and structs with byrefs are not saved, as in RyuJIT: they read as zero after resumption.

Refused, so RyuJIT compiles them: an await or `ret` inside a handler, a pinned local that lives across an await, a synchronized async method, and a data area whose offsets do not fit into Flags.

### A minimal set of checks

Call with synchronous completion; suspension in a loop, in try/catch/finally with an exception, in a generic shared method, with a struct result with GC fields, with live vectors; ConfigureAwait(false); a custom SynchronizationContext; AsyncLocal changes across an await; GC stress in between.
