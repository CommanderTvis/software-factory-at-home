# Different diagnostics

The answer of `sfah check` is compared with: stock csc. SDK 11.0.100, seed 6100. Steps before shrinking: 1, after: 1, runs: 50.

What happened: Roslyn reports problems with loading analyzers before the check itself, and the answer held only the output of the check. So CS8033 (no analyzers in the assembly) was lost, together with CS8032 and CS8034.

Fixed together with deep reuse: the early messages are part of the answer, name the path that MSBuild gave, and a root remembers that some analyzer did not load. Tests: `analyzer_loading_problems_are_reported_like_csc` and `problems_of_an_analyzer_made_by_msbuild_name_its_own_path` in `tests/e2e.rs`. The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, state: full check

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: warning CS8033: The assembly Gen/bin/Debug/net11.0/Gen.dll does not contain any analyzers.
```
