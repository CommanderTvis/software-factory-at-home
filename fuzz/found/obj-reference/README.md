# False red

The answer of `sfah check` is compared with: sfah check --no-cache. SDK 11.0.100. Found by the fuzzer on `mise run fuzz public --as-is` (GuardClauses, the TunnelVisionLabs.ReferenceAssemblyAnnotator package in `netstandard2.0`), simplified by hand: the case does not use the package.

The cause is in `worker/src/ProjectPlan.cs`. One project plan is stored for all worktrees with the same project files. If an MSBuild target put an assembly into `obj` and referenced it, the file exists only where MSBuild ran. `ParseCapture` stores in `Generated` the files from `obj` that are passed as sources, but not the references. In the second worktree the plan comes from the cache, the file is missing, and `csc` answers with CS0006. The same happens after `obj` is deleted. `sfah check --no-cache` in that worktree helps.

The fix is next to this file, in `fix.patch`: a plan counts as stale if a reference inside the worktree is not on disk and is not the output of another project in the plan. Then MSBuild runs and creates it. With it the case does not reproduce. The patch is not applied to the worker: another session is changing `ProjectPlan.cs` now.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

1. worktree 0, no change
2. worktree 1, no change

## Difference

```
extra:   error CS0006: Metadata file 'obj/Debug/net11.0/made/Microsoft.Build.Framework.dll' could not be found
```
