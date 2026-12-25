# Different diagnostics

The answer of `sfah check` is compared with: stock csc. SDK 11.0.100, seed 6100. Steps before shrinking: 1, after: 1, runs: 50.

The cause is in `worker/src/CompilerHost.cs` and `RoslynCompiler.cs`. Roslyn reports problems with loading analyzers before the check itself, while `Run` returns only `CheckOutput`, that is, the output of the check. So CS8033 (no analyzers in the assembly) is lost, and, judging by the code, so are CS8032 and CS8034 (an analyzer could not be created or loaded); those two were not tested. The exit code is right, only the warning disappears. With `TreatWarningsAsErrors` this may become a false green, which was not tested either.

Just adding the early output to `CheckOutput` is not enough: the message would name the shadow copy of the generator instead of `bin`. Another session is changing `CompilerHost.cs` now, so there is no fix here.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, state: full check

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: warning CS8033: The assembly Gen/bin/Debug/net11.0/Gen.dll does not contain any analyzers.
```
