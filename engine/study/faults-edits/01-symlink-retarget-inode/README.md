# Symlink retarget to a file with the same size, mtime, and ctime

- Base commit: `fe10cb029c523653623488e330317fbc87e3b00c`
- Project: minimal single-project repo (`Core.csproj`, `shared/SymA.cs`, `shared/SymB.cs`, `SymLink.cs -> shared/SymA.cs`)
- SDKs: `11.0.100` (check `10.0.404` run for confirmation)

## Exact command

```bash
env -u DOTNET_ROOT ./scripts/mise exec -- dotnet run --file engine/study/faults-edits/01-symlink-retarget-inode/repro.cs -- --sdk 11.0.100
```

## What stock gives

Two clean stock builds after retargeting `SymLink.cs` from `shared/SymA.cs` to `shared/SymB.cs` both emit `symB-0001` in `Core.dll`.

## What Software Factory at Home gives

The engine detects the symlink change via `FileState` (inode changed), invokes `QuickEdit`, prints `compiled 1, copied 0`, and leaves `symA-0001` in `Core.dll`. On the next build it reports `nothing changed`.

## Cause

`FileHashes.Get` in `worker/src/Caches.cs` (lines 79 and 92-94) keys its cache by `Stamp(state.Length, state.Written, state.Changed)` without `state.Node` (inode). When `SymA.cs` and `SymB.cs` are created in the same filesystem timestamp tick with identical byte length, retargeting `SymLink.cs` leaves `(Length, Written, Changed)` unchanged, so `FileHashes` returns the cached SHA-256 of `SymA.cs` and the compiler result cache serves the old assembly.
