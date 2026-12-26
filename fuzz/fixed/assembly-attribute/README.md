# Different diagnostics

The answer of `sfah check` is compared with: the full check inside the worker. SDK 11.0.100, seed 42000. Steps before shrinking: 424, after: 2, runs: 610.

What happened: `Kit` became CLS-compliant through an attribute of the assembly. Its types stayed the same, so `Use` kept warnings that no longer hold. `InternalsVisibleTo` and `Experimental` on an assembly had the same gap.

Fixed: when the attributes of a referenced assembly change, except its version, title and build settings, the project is checked in full (`worker/src/Reuse/Surface.cs`). The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, earlier state: 
2. worktree 0, attribute: Kit/Friends.cs: [assembly: CLSCompliant(true)]

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
extra:   {root}/Use/Limits.cs(9,35): warning CS3001: Argument type 'Level' is not CLS-compliant
extra:   {root}/Use/Players.cs(19,43): warning CS3001: Argument type 'Sequence' is not CLS-compliant
extra:   {root}/Use/Players.cs(8,37): warning CS3001: Argument type 'Sequence' is not CLS-compliant
extra:   {root}/Use/Shapes.cs(16,30): warning CS3001: Argument type 'Shape' is not CLS-compliant
extra:   {root}/Use/Shapes.cs(25,37): warning CS3001: Argument type 'Shape' is not CLS-compliant
extra:   {root}/Use/Shapes.cs(5,14): warning CS3009: 'Oval': base type 'Shape' is not CLS-compliant
```
