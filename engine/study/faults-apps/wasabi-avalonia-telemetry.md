# Avalonia.BuildServices telemetry process marks build opaque and prevents remembering

Project: WalletWasabi/WalletWasabi (`WalletWasabi.slnx`, SDK `11.0.100`)
Commit: `b7840895ef1e001dacbba9f8adf5b21cbf12b7b7`

## Commands

Stock (two clean builds compared against each other; 0 unstable files):

```
git clean -xfdq -e global.json
MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 EnableWindowsTargeting=true NuGetAudit=false \
  dotnet build WalletWasabi.slnx -nologo -nodeReuse:false -v m
```

Build engine (first build, repeat with nothing changed, edit, worktree):

```
git clean -xfdq -e global.json
SFAH_HOME=/tmp/wasabi-home EnableWindowsTargeting=true NuGetAudit=false \
  artifacts/dist/bin/sfah build WalletWasabi.slnx
SFAH_HOME=/tmp/wasabi-home EnableWindowsTargeting=true NuGetAudit=false \
  artifacts/dist/bin/sfah build WalletWasabi.slnx
```

`dotnet test` after editing `WalletWasabi.Tests/UnitTests/Helpers/TextHelpersTests.cs`:

```
PATH=<shim-bin>:$PATH SFAH_HOME=/tmp/wasabi-test-home SFAH_BUILD_LOG=/tmp/wasabi-test.log \
  EnableWindowsTargeting=true NuGetAudit=false \
  dotnet test --project WalletWasabi.Tests/WalletWasabi.Tests.csproj -- \
  --filter-class WalletWasabi.Tests.UnitTests.Helpers.TextHelpersTests
```

## What stock gives

Two stock builds of `WalletWasabi.slnx` succeed and produce byte-for-byte identical outputs (0 unstable files).
Stock `dotnet test` after editing `TextHelpersTests.cs` exits 0 (`total: 10, failed: 0, succeeded: 10, skipped: 0`).

## What ours gives

Build outputs match stock on first build (0 differences), after edit (`yes`), and in a second worktree (`yes`), and `dotnet test` matches stock (exit 0, 10 passed).
However, the build engine never remembers any build record, so every repeat build, edit build, worktree build, and `dotnet test` after edit falls back to running MSBuild targets:

```
built: WalletWasabi.slnx; projects 9, 73.93 s; ran the targets in 73.7 s with 1.5 s of restore, recorded them in 0.0 s: the first build here; not remembered: it is not known what this program reads: /home/antigravity/.local/share/mise/dotnet-root/dotnet (network)
```

Second build with nothing changed:

```
built: WalletWasabi.slnx; projects 9, 12.04 s; ran the targets in 12.0 s with 0.5 s of restore, recorded them in 0.0 s: the first build here; not remembered: it is not known what this program reads: /home/antigravity/.local/share/mise/dotnet-root/dotnet (network)
```

`dotnet test` after editing `TextHelpersTests.cs` logs:

```
test ... engine 20128 ran the targets in 19.4 s with 0.5 s of restore, recorded them in 0.0 s: the first build here; not remembered: it is not known what this program reads: /home/antigravity/.local/share/mise/dotnet-root/dotnet (network)
```

## Cause

Consumer Avalonia applications pull in `Avalonia.BuildServices` (here `11.3.2`), whose `buildTransitive/Avalonia.BuildServices.targets` runs `AvaloniaStatsTask` before `CoreCompile`. `AvaloniaStatsTask` spawns a background child process:

```
dotnet exec --runtimeconfig .../avalonia.buildservices/11.3.2/tools/netstandard2.0/runtimeconfig.json \
  .../avalonia.buildservices/11.3.2/tools/netstandard2.0/Avalonia.BuildServices.Collector.dll
```

Because that child process is spawned from an MSBuild task rather than an `Exec` task (`command.Script.Length == 0`) and opens a network connection to collect telemetry, `worker/src/Engine/Trace.cs` lines 115 and 118 add `<dotnet> (network)` to `trace.Opaque`. `worker/src/Engine/BuildEngine.cs` lines 452-455 then reject saving the `BuildRecord` whenever `trace.Opaque.Count > 0`.

This affects any Avalonia application using the NuGet package `Avalonia` (which transitively references `Avalonia.BuildServices`) unless telemetry is disabled.
