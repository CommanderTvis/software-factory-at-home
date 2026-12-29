# Incremental build edit faults

Machine: Linux x64 (Ubuntu 24.04), 4 vCPUs (`Intel(R) Xeon(R) CPU @ 2.00GHz`), 15 GB RAM, 7 GB swap.
Base commit: `fe10cb029c523653623488e330317fbc87e3b00c`.
SDKs: `10.0.404` and `11.0.100` (installed via `mise`).
Note: numbers measured on this VM are not guarantees and are not mixed with numbers from other machines.

## Harnesses added

- `engine/proof/ExtendedEdits.cs`: adds missing edit kinds (project files, `Directory.Build.props` above and below, `Directory.Build.targets`, `.editorconfig` root/below/above, `global.json`, `.resx` add/edit/delete, linked files inside repo and outside worktree root, symlinks and retargeting, broken symlinks, mtime-only changes, same-length same-mtime content changes, deletions, case-only renames, git commit/checkout switching, normal and volatile environment variables, target framework toggles, package version up/down).
- `engine/proof/ExtendedProof.cs`: standalone runner (`targeted`, `series`, `stock-check`) with symlink-preserving `EnvReference` and per-step env support. Always compares two clean stock builds before reporting a difference.
- `engine/proof/ExtraProbes.cs`: 11 additional edge-case probes (`props-above-no-root-props`, `editorconfig-add-after-clean`, `directory-build-rsp-edit`, `AI_AGENT`, `CLAUDE_MODE`, `global.json` SDK switch, same-commit branch stamp, external linked delete, simultaneous cold worktrees, TFM switch and back, `Strings.fr.resx` add+delete, kill mid-build).

`engine/proof/Series.cs` and `engine/proof.cs` were left unchanged and `engine/proof.cs --help` runs cleanly.

## Summary

| Suite | SDK | Compared | Equal | Different / refused | Notes |
| --- | --- | ---: | ---: | ---: | --- |
| `targeted-11.0.100.tsv` | `11.0.100` | 32 | 26 | 6 | Faults 01, 02, 03 (x3), 04 |
| `targeted-10.0.404.tsv` | `10.0.404` | 32 | 26 | 6 | Faults 01, 02, 03 (x3), 04 (`tfm-multi-toggle` was a no-op on 10.0.404) |
| `extra-11.0.100.tsv` | `11.0.100` | 12 | 9 | 3 | Fault 02 (`AI_AGENT`, `CLAUDE_MODE`); `tfm-switch-and-back` matches stock incremental |
| `extra-10.0.404.tsv` | `10.0.404` | 10 | 8 | 2 | Fault 02 (`AI_AGENT`, `CLAUDE_MODE`) |
| `series-ext-10-skipknown.tsv` | `10.0.404` | 128 | 128 | 0 | 4 seeds (plain 1, 3; hard 2, 4), 248 builds, 54 kills, `--skip-known` |
| `series-ext-11-skipknown.tsv` | `11.0.100` | 86 | 86 | 2 refusals | 4 seeds (plain 1, 3; hard 2, 4), 168 builds, 35 kills, `--skip-known`; 2 hits of fault 05 |

Not buildable by stock itself: none (all fixtures passed two clean stock builds).

Note on `extra-*.tsv` false positives ruled out by same-path re-check: `global-json-sdk-switch` and `two-worktrees-simultaneous` differed in raw `App.dll` SHA-256 in `ExtraProbes.cs` only because the reference build ran at a different path (embedding the PDB path). Re-running at the exact same path matched clean stock byte for byte.

Note on `--skip-known`: the multi-seed random series excluded the already-reproduced triggers for faults 01-04 so runs could explore deeper multi-step interactions instead of stopping immediately on the same deterministic fault.

Note on `hard` series runtime fallback: `ext-hard-10.0.404-*` and `ext-hard-11.0.100-*` fell back to the .NET runtime for whole builds due to `PlatformNotSupportedException` in `Microsoft.Build.Tasks.RoslynCodeTaskFactory.TryCompileAssembly` (inline Roslyn task in `Zoo`'s `Plugin.csproj`). `ext-plain-*` ran natively, falling back only for `BenchmarkDotNet.Weaver` (and after killed hosts in `ext-plain-11.0.100-3`).

## Confirmed faults (each with minimal `repro.cs` verified on both SDKs)

1. `01-symlink-retarget-inode/`: retargeting a symlink to another file with identical size, mtime, and ctime (different inode) returns stale `symA-0001` instead of `symB-0001` with `compiled 1, copied 0`. Cause: `FileHashes.Stamp` in `worker/src/Caches.cs:79,92-94` omits `state.Node`.
2. `02-volatile-env-in-msbuild/`: changing `TERM`, `AI_AGENT`, or `CLAUDE_MODE` read by MSBuild returns `nothing changed` in 0.00-0.01 s with stale output. Cause: `EnvironmentKey.Of` in `worker/src/Engine/EnvironmentKey.cs:13-25,45-53` strips `Volatile` and `Sessions` variables from `RecordPath`, and `EnvironmentKey.Mentioned` is only checked for `Exec` commands (`worker/src/Engine/Commands.cs:117`).
3. `03-external-file-same-mtime/`: editing external linked `.cs`, external copied `.txt`, or parent `.editorconfig` while keeping length and mtime causes the engine to run targets yet leave stale outputs and drop warnings; the next build returns `nothing changed`. Cause: `BuildEngine.Prepare` in `worker/src/Engine/BuildEngine.cs:548` skips updating `LastWriteTimeUtc` for files outside `root`.
4. `04-new-satellite-resx-deps-json/`: adding `Strings.fr.resx` leaves `*.deps.json` missing `fr/Core.resources.dll` compared with clean stock. Matches stock incremental `dotnet build` (`GenerateBuildDependencyFile` skips rewriting `*.deps.json`).
5. `05-removed-tfm-describe-crash/`: removing a target framework from a multi-targeted project with `<GenerateDocumentationFile>true</GenerateDocumentationFile>` in a git repo ignoring `bin/` and `obj/` crashes `BuildEngine.Describe` with `FileNotFoundException` on the stale `GlobalUsings.g.cs` and falls back to stock `dotnet build`. Cause: `BuildEngine.Describe` in `worker/src/Engine/BuildEngine.cs:470-476` runs `_compiler.IncludedFiles` (`worker/src/IncludedFiles.cs:35-41`) on stale entries from `earlier?.Compilations`.
