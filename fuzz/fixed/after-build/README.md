# False green

The answer of `sfah check` is compared with: sfah check --no-cache. SDK 11.0.100, seed 0. Found by the fuzzer, simplified by hand.

What happened: after `dotnet build` the CoreCompile target was skipped as up to date, `sfah-capture.targets` recorded the project without csc arguments, and `ProjectPlans.ParseCapture` silently dropped it from the plan. Fixed, the case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, build: dotnet build
2. worktree 0, member: rename: Root.cs → Renamed.cs, method Old → New

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: {root}/Leaf/Leaf.cs(1,60): error CS0117: 'Root' does not contain a definition for 'Old'
```
