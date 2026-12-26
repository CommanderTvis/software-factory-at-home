# False green

The answer of `sfah check` is compared with: the full check inside the worker. SDK 10.0.404, seed 23012. Steps before shrinking: 40, after: 2, runs: 634.

What happened: without `namespace` the line ` Use;` is a statement outside any type, which a library may not have. Only the search for the entry point reports that, and the check of the edit ran it for applications only. A correct statement in a library passed as green.

Fixed: the search runs for every project, and files with such statements are always checked again (`worker/src/Reuse/Overlaid.cs`). The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, earlier state: 
2. worktree 0, broken syntax: Use/Players.cs: removed token namespace, position 12

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: {root}/Use/Players.cs(3,2): error CS8805: Program using top-level statements must be an executable.
```
