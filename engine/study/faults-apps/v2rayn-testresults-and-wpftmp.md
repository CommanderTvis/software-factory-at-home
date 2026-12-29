# v2rayN: Avalonia telemetry opaque build and TestResults folder breaking dotnet test quick edit

Project: 2dust/v2rayN (`v2rayN/v2rayN.slnx`, SDK `10.0.404`)
Commit: `565b03df92254412a9365bee3c4d6cc8fbd334c6`

## Commands

Build comparison:

```
git clean -xfdq -e global.json
SFAH_HOME=/tmp/v2rayn-home EnableWindowsTargeting=true NuGetAudit=false \
  artifacts/dist/bin/sfah build v2rayN/v2rayN.slnx
```

`dotnet test` after editing `v2rayN/ServiceLib.Tests/Fmt/AnytlsFmtTests.cs` (TUnit on Microsoft.Testing.Platform):

```
PATH=<shim-bin>:$PATH SFAH_HOME=/tmp/v2rayn-test-home SFAH_BUILD_LOG=/tmp/v2rayn-test.log \
  EnableWindowsTargeting=true NuGetAudit=false \
  dotnet test --project v2rayN/ServiceLib.Tests/ServiceLib.Tests.csproj -- \
  --treenode-filter '/*/*/AnytlsFmtTests/*'
printf '\n// edited-for-test\n' >> v2rayN/ServiceLib.Tests/Fmt/AnytlsFmtTests.cs
PATH=<shim-bin>:$PATH SFAH_HOME=/tmp/v2rayn-test-home SFAH_BUILD_LOG=/tmp/v2rayn-test.log \
  EnableWindowsTargeting=true NuGetAudit=false \
  dotnet test --project v2rayN/ServiceLib.Tests/ServiceLib.Tests.csproj -- \
  --treenode-filter '/*/*/AnytlsFmtTests/*'
```

## What stock gives

Two clean stock builds succeed. The only files differing between the two stock builds are WPF's randomly named temporary intermediate files `v2rayN/v2rayN.Windows/obj/Debug/net10.0-windows10.0.19041.0/net10.0-windows10.0.19041.0/v2rayN.Windows_<8chars>_wpftmp.*` and `v2rayN.pdb` (13 files varied between Stock 1 and Stock 2).
Stock `dotnet test` after editing `AnytlsFmtTests.cs` exits 0 (`total: 4, failed: 0, succeeded: 4, skipped: 0`).

## What ours gives

1. Solution build (`v2rayN/v2rayN.slnx`): produces the same outputs as stock apart from WPF's random 8-character `_wpftmp` filenames (which `engine/proof/Trees.cs:35` does not mask because its regex matches 10-character tokens `[a-z0-9]{10}`). However, the solution build is never remembered (`again = targets`, `worktree = targets`) due to `Avalonia.BuildServices.Collector.dll`:

```
built: v2rayN.slnx; projects 10, 111.16 s; ran the targets in 42.6 s with 4.2 s of restore, recorded them in 0.0 s: the first build here; not remembered: it is not known what this program reads: /home/antigravity/.local/share/mise/dotnet-root/dotnet (network)
```

2. `dotnet test` on `v2rayN/ServiceLib.Tests/ServiceLib.Tests.csproj` (which does not use Avalonia) matches stock outcomes (exit 0, 4 passed), but after editing `AnytlsFmtTests.cs` it misses the quick-edit path and reruns MSBuild targets (12.8 s):

```
test .../v2rayN/ServiceLib.Tests engine 12802 ran the targets in 9.1 s with 1.3 s of restore, recorded them in 3.6 s: .../v2rayN/ServiceLib.Tests/TestResults: appeared
```

## Cause

1. Solution opaque build: same `Avalonia.BuildServices` `AvaloniaStatsTask` fault as `wasabi` (`worker/src/Engine/Trace.cs:115,118`, `worker/src/Engine/BuildEngine.cs:452-455`).
2. `TestResults: appeared` on `dotnet test`: during the first `dotnet test`, MSBuild evaluates the project folder before tests execute, so `Facts` records the directory entries of `v2rayN/ServiceLib.Tests/` without `TestResults`. After the build succeeds, `dotnet test --no-build` runs the Microsoft.Testing.Platform / TUnit test binary, which creates `v2rayN/ServiceLib.Tests/TestResults/` for test artifacts. On the next `dotnet test` after a C# edit, `worker/src/Engine/QuickEdit.cs:46` checks `Demand(kind == Change.Edited, path, kind == Change.Added ? "appeared" : "disappeared")` and rejects quick edit because `TestResults` appeared in the watched directory.
3. Harness note: `engine/proof/Trees.cs:35` `Random()` only masks 10-char `[a-z0-9]{10}` tokens, not WPF's 8-char `_[a-z0-9]{8}_wpftmp` project temp names produced under `EnableWindowsTargeting=true`.
