# Proof harness Trees.Random() does not mask 8-character WPF *_wpftmp intermediate names

Projects:
- `2dust/v2rayN` (`v2rayN/v2rayN.slnx`, commit `565b03df92254412a9365bee3c4d6cc8fbd334c6`, SDK `10.0.404`)
- `protobuf-net/protobuf-net.Grpc` (`protobuf-net.Grpc.slnx`, commit `3471179ce47470ed8858c9f5cb69314c5e00dbcc`, SDK `10.0.404`)

## Commands

Two clean stock builds with the harness environment (`EnableWindowsTargeting=true`):

```
git clean -xfdq -e global.json
MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 EnableWindowsTargeting=true NuGetAudit=false \
  dotnet build protobuf-net.Grpc.slnx -nologo -nodeReuse:false -v m
```

Build engine:

```
git clean -xfdq -e global.json
SFAH_HOME=/tmp/pbgrpc-home EnableWindowsTargeting=true NuGetAudit=false \
  artifacts/dist/bin/sfah build protobuf-net.Grpc.slnx
```

## What stock gives

Two clean stock builds of `protobuf-net.Grpc.slnx` differ from each other on 4 WPF temporary intermediate files whose names embed a random 8-character token from `Path.GetRandomFileName()`:

- Stock 1: `.../TraderSys.FullStockTickerClientApp_51yxotro_wpftmp.{AssemblyInfo.cs,AssemblyInfoInputs.cache,GeneratedMSBuildEditorConfig.editorconfig,assets.cache}`
- Stock 2: `.../TraderSys.FullStockTickerClientApp_riwzrek4_wpftmp.{AssemblyInfo.cs,AssemblyInfoInputs.cache,GeneratedMSBuildEditorConfig.editorconfig,assets.cache}`

The same happens in `2dust/v2rayN` for `v2rayN.Windows_<8chars>_wpftmp.*` (Stock 1 `_osxbydd2_wpftmp`, Stock 2 `_qq2kh4h0_wpftmp`).

## What ours gives

All real build outputs across all 71 target-projects in `protobuf-net.Grpc.slnx` match stock byte-for-byte on first build, after edit (2.20 s, `compiled 18, copied 68`), and in a second worktree. However, the proof harness (`engine/proof/Trees.cs`) reports 8 false differences (4 `extra` + 4 `missing`) because the engine build generates its own random 8-character `_wpftmp` token (`_bb1ibupg_wpftmp`, `_32rajrp5_wpftmp`) that does not collapse to the same masked name as Stock 1 or Stock 2.

## Cause

`engine/proof/Trees.cs:35` defines `Random()` as:

```csharp
[GeneratedRegex(@"\b[a-z0-9]{10}\b|...")]
```

This masks 10-character StaticWebAssets fingerprints, but does not match WPF's `_[a-z0-9]{8}_wpftmp` temporary project names created during `GenerateTemporaryTargetAssembly`. As a result, `Trees.MaskedName` (`engine/proof/Trees.cs:45`) leaves the 8-character random token unmasked, causing `Repositories.Differences` (`engine/proof/Repositories.cs:92-120`) to loop all 6 retries of `FreshStock` and still report false extra/missing differences on any solution containing a WPF project under `EnableWindowsTargeting=true`.
