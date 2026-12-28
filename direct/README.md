# Direct AOT compiler

Turns IL into a finished Linux x64 executable without RyuJIT, an object file or a linker. It is for the loop of an agent that publishes a NativeAOT program and tests it; releases stay with the stock compiler.

It is work in progress. What works and what is measured is in [docs/direct-aot.md](../docs/direct-aot.md) once that document exists.

## Parts

- `compiler/Jit`: the code generator. It takes the place of RyuJIT behind the same interface, so ILC's decisions about calls, layouts and lookups stay the same.
- `compiler/Link`: writes the executable, with the native runtime libraries already resolved.
- `compiler/Graph`: the whole-program analysis on all cores.
- `patches/`: the changes to ILC itself. The sources are downloaded, never stored here.
- `tests/`, `bench/`: programs that are built by the stock compiler and by this one and compared.

`mise run direct:build` builds the compiler. `mise run direct:build -- dev` builds it faster, but the result runs slower.
