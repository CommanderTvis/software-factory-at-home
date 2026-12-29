# External files edited with same length and mtime stay stale

- Base commit: `fe10cb029c523653623488e330317fbc87e3b00c`
- Project: minimal repo inside `work/p/repo` with external files in `work/outside/` and `work/p/.editorconfig`
- SDKs: `11.0.100` (check `10.0.404` run for confirmation)

## Exact command

```bash
env -u DOTNET_ROOT ./scripts/mise exec -- dotnet run --file engine/study/faults-edits/03-external-file-same-mtime/repro.cs -- --sdk 11.0.100
```

## What stock gives

Two clean stock builds after editing each external file (keeping the same byte length and mtime):
- linked source `../outside/Outside.cs`: `Core.dll` contains `outside-0002`
- copied file `../outside/ext.txt`: `bin/.../ext.txt` contains `ext-0002`
- parent `../.editorconfig` (`CS0219` `none` -> `warning`): emits `warning CS0168` and `warning CS0219`

## What Software Factory at Home gives

The engine detects each edit via `ctime` and prints `ran the targets: ... changed outside of the worktree`, yet:
- `Core.dll` still contains `outside-0001`
- `bin/.../ext.txt` still contains `ext-0001`
- compiler output has zero warnings instead of `warning CS0168` and `warning CS0219`

A subsequent build reports `nothing changed` while outputs remain stale.

## Cause

`BuildEngine.Prepare` in `worker/src/Engine/BuildEngine.cs` (line 548) skips updating `LastWriteTimeUtc` for any changed file outside `root`:

```csharp
if (kind == Change.Removed || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
    continue;
```

Because the file's mtime was preserved, MSBuild's own timestamp-based incremental checks (`CoreCompile`, `_CopyOutOfDateSourceItemsToOutputDirectory`) skip rebuilding/copying the file.
