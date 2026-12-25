# False red

The answer of `sfah check` is compared with: sfah check --no-cache. SDK 11.0.100. Found by the fuzzer on `mise run fuzz public --as-is` (GuardClauses, the TunnelVisionLabs.ReferenceAssemblyAnnotator package in `netstandard2.0`), simplified by hand: the case does not use the package.

What happened: one project plan serves all worktrees with the same project files. If an MSBuild target put an assembly into `obj` and referenced it, the file existed only where MSBuild ran, and a second worktree got CS0006.

Fixed: the plan keeps such assemblies in the shared cache (`GeneratedAssemblies` in `ProjectPlan.cs`), and every worktree reads them from there. The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

1. worktree 0, no change
2. worktree 1, no change

## Difference

```
extra:   error CS0006: Metadata file 'obj/Debug/net11.0/made/Microsoft.Build.Framework.dll' could not be found
```
