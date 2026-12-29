# memorypack (`Cysharp/MemoryPack`)

## Metadata
- Repository: `Cysharp/MemoryPack`
- Commit: `239ffa0df2f7ccad63d276457557b49e88acae4b`
- Solution: `MemoryPack.sln`
- SDK: `10.0.404`

## Exact commands
```bash
env -u DOTNET_ROOT -u CI -u GITHUB_ACTIONS -u GITHUB_ENV -u GITHUB_OUTPUT -u GITHUB_PATH -u GITHUB_STATE -u GITHUB_STEP_SUMMARY \
  ./scripts/mise run engine:proof -- repositories --list engine/study/repositories-libraries.txt memorypack
```

## What stock gives (two clean stock builds compared with each other)
Two clean stock builds (`dotnet build MemoryPack.sln -nologo -nodeReuse:false -v m`) succeed across all 24 projects, and already differ from each other on a random-named TypeScript MSBuild output list file in `obj/`:
- Stock build 1 produces `sandbox/SandboxWebApp/obj/Debug/net7.0/Tscbff83892.out`
- Stock build 2 produces `sandbox/SandboxWebApp/obj/Debug/net7.0/Tsc4b680772.out`

(They also differ on `staticwebassets.build.json`, `staticwebassets.build.endpoints.json`, and `SandboxWebApp.staticwebassets.endpoints.json`, which are already masked.)

The `Tsc<8-hex>.out` file is a list of generated `.js` / `.js.map` paths written by `Microsoft.TypeScript.MSBuild` (`4.9.0-beta`).

## What ours gives
- First build: succeeds (`24` projects, `targets`). `engine:proof` reports `2` differences:
  - `extra sandbox/SandboxWebApp/obj/Debug/net7.0/Tsc1363c731.out`
  - `missing sandbox/SandboxWebApp/obj/Debug/net7.0/Tscbff83892.out`
  - Also prints: `not remembered: sandbox/SandboxWebApp/wwwroot/js/memorypack/AllConvertableType.ts changed during the build` (because `MemoryPack.Generator` writes `.ts` files into the source tree during compilation, so `Again` runs `targets` instead of `nothing`).
- Edit: succeeds via `quick` (`compiled 10, copied 57` in `1.72 s`), `engine:proof` reports `no (2)` on `Tsc1363c731.out` vs `Tsca0208eae.out`.
- New worktree: succeeds via `targets` (`FindConfigFiles` in `TypeScript.Tasks.dll` may depend on the path), `engine:proof` reports `no (2)` on `Tsc4edb5508.out` vs `Tsc782d8323.out`.

## Classification and cause in source
Not a build-engine output divergence: every real build output matches stock byte-for-byte. The 2 reported differences are stock non-determinism from `Microsoft.TypeScript.MSBuild`'s random `Tsc<8-hex>.out` filename that the comparison harness fails to mask.

In `engine/proof/Trees.cs:35` and `engine/proof/Trees.cs:45`:
- `Random()` matches `\b[a-z0-9]{10}\b` (10 lowercase alphanumeric characters), whereas `Tsc4edb5508` is 11 characters starting with uppercase `T` (`Tsc` + 8 hex digits).
- As a result, `Trees.MaskedName(path)` leaves each `Tsc<8-hex>.out` filename unmasked, so `Snapshot.Vary` adds the two literal stock filenames (`Tscbff83892.out`, `Tsc4b680772.out`) to `unstable`, and every subsequent build produces a new unmatched filename. This also triggers 6 extra stock verification rebuilds per comparison phase (`engine/proof/Repositories.cs:92-120`), extending the run to 25.5 minutes.
