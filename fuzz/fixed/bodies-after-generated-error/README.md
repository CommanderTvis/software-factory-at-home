# Different diagnostics

The answer of `sfah check` is compared with: stock csc. SDK 10.0.404, seed 5. Steps before shrinking: 1, after: 1, runs: 79. Shrinking ran out of time, the case may not be minimal.

What happened: a generator produced code with a syntax error. `csc` learns of it only when it is about to emit, so it still binds the method bodies and reports their errors and warnings too. `sfah check` stopped before the bodies. Both answers were red, but ours did not name every error.

Fixed: `RootCheck.Run` binds the bodies when the only errors so far are parse errors of generated files. The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, state: full check

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: {root}/Core/Rules.cs(10,22): error CS1061: 'Order' does not contain a definition for 'Lines' and no accessible extension method 'Lines' accepting a first argument of type 'Order' could be found (are you missing a using directive or an assembly reference?)
missing: {root}/Core/Rules.cs(12,18): error CS0103: The name 'Limits' does not exist in the current context
missing: {root}/Core/Rules.cs(14,18): error CS0103: The name 'Limits' does not exist in the current context
missing: {root}/Core/Rules.cs(17,34): error CS1061: 'Order' does not contain a definition for 'Comment' and no accessible extension method 'Comment' accepting a first argument of type 'Order' could be found (are you missing a using directive or an assembly reference?)
missing: {root}/Core/Rules.cs(17,54): error CS0103: The name 'Limits' does not exist in the current context
missing: {root}/Core/Rules.cs(27,18): warning CS0169: The field 'Counter.closed' is never used
missing: {root}/Core/Rules.cs(30,25): warning CS0649: Field 'Counter.Opened' is never assigned to, and will always have its default value 0
missing: {root}/Core/Rules.cs(32,32): error CS0103: The name 'Limits' does not exist in the current context
missing: {root}/Core/Rules.cs(9,9): error CS0103: The name 'Pricing' does not exist in the current context
```
