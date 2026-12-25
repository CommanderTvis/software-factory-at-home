# Different diagnostics

The answer of `sfah check` is compared with: sfah check --no-cache. SDK 11.0.100, seed 6000. Found by the fuzzer, simplified by hand.

The cause is in `worker/src/SolutionRunner.cs`. If a generator from the same solution has an error inside a method, it has a reference assembly but no real one. `Run` skips a dependent project only when there is no reference assembly, and `Substitute` leaves the path into `bin` in the arguments. After `dotnet build` the old generator is there, and the dependent project is checked with it. Without a build there is nothing there, and `csc` adds an extra error CS0006. The answer is red in both cases: the error in the generator itself is shown.

The fix is next to this file, in `fix.patch`: the dependent project is skipped with the usual message «пропущен, ошибки в проекте» (skipped, errors in the project). With it the case does not reproduce. The patch is not applied to the worker: another session is changing `SolutionRunner.cs` now.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

1. worktree 0, build: dotnet build
2. worktree 0, body: literal: Gen.cs: the expression does not compile

## Difference

```
missing: error CS0006: Metadata file 'Gen/bin/Debug/net11.0/Gen.dll' could not be found
```
