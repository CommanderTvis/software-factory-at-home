# False green

The answer of `sfah check` is compared with: the full check inside the worker. SDK 10.0.404, seed 8006. Steps before shrinking: 60, after: 2, runs: 603.

What happened: `Use` awaits a value whose awaiter type `Waiter2` comes from an unchanged method of `Kit` and is named nowhere in the file. When `Waiter2` lost its interface, the check of the edit looked for members that mention the type only in assemblies that refer to `Kit`, not in `Kit` itself, and the file was not checked again.

Fixed: types of the changed assembly take part in the search too (`AddReferences` in `worker/src/Reuse/Overlaid.cs`). The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, earlier state: 
2. worktree 0, base type: Kit/Work.cs: Waiter2: without base types

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: {root}/Use/Tasks.cs(10,36): error CS4027: 'Waiter2' does not implement 'INotifyCompletion'
```
