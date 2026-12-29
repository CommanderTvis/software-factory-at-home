# csharpier (`belav/csharpier`)

## Metadata
- Repository: `belav/csharpier`
- Commit: `f228d9aa27133c898af0c834b519d8d8aabc5ba9`
- Solution: `CSharpier.slnx`
- SDK: `11.0.100`

## Exact commands
```bash
env -u DOTNET_ROOT -u CI -u GITHUB_ACTIONS -u GITHUB_ENV -u GITHUB_OUTPUT -u GITHUB_PATH -u GITHUB_STATE -u GITHUB_STEP_SUMMARY \
  ./scripts/mise run engine:proof -- repositories --list engine/study/repositories-libraries.txt csharpier
```

## What stock gives (two clean stock builds compared with each other)
Two clean stock builds (`dotnet build CSharpier.slnx -nologo -nodeReuse:false -v m`) succeed across all 17 projects.
- `Src/CSharpier.Playground/CSharpier.Playground.csproj` runs target `DebugEnsureNodeEnv` (`Condition=" '$(Configuration)' == 'Debug' And !Exists('$(SpaRoot)node_modules') "`), invoking `npm install` in `ClientApp/` and creating `ClientApp/node_modules/**` (including executable files under `node_modules/*/bin/*`). In a second stock build (both clean and incremental after edit), all `node_modules/*/bin/*` files are present.
- Between two clean stock builds, `TUnit.Core.SourceGenerator` emits four generated files whose names include a random 32-hex-character GUID, e.g.:
  - Build 1: `Dynamic-CSharpFormatting-eddd69fbd7d842bcbd35bf29214f5425.Generated.cs`
  - Build 2: `Dynamic-CSharpFormatting-0f1cf520c88c428198ec12894e05853e.Generated.cs`

## What ours gives
- First build: succeeds (`17` projects, `targets`), `Differences = 8` (only the 4 TUnit `Dynamic-*-<32-hex>.Generated.cs` extra/missing pairs).
- Nothing changed (`Again`): runs `targets` (`the command npm install uses the network`), then detects 4,522 files in `ClientApp/node_modules/**` as leftovers (`from empty folders, because nothing asked for Src/CSharpier.Playground/ClientApp/node_modules/@vitejs/plugin-react/node_modules/estree-walker/README.md and 4521 more`) and calls `Clear(record, order.Root)` before retrying targets.
- New worktree: succeeds (`targets`, `StrongNamer.AddStrongName`), `WorktreeSame = no (8)` (only the 4 TUnit GUID filename pairs).
- Edit: succeeds (`targets`, `~/.npm/_cacache/... changed outside of the worktree`), `EditSame = no (26)`:
  - 14 genuinely missing files inside `Src/CSharpier.Playground/ClientApp/node_modules/*/bin/*`:
    - `node_modules/@babel/parser/bin/babel-parser.js`
    - `node_modules/@vitejs/plugin-react/node_modules/resolve/bin/resolve`
    - `node_modules/codemirror/bin/source-highlight`
    - `node_modules/esbuild-linux-64/bin/esbuild`
    - `node_modules/esbuild/bin/esbuild`
    - `node_modules/jsesc/bin/jsesc`
    - `node_modules/nanoid/bin/nanoid.cjs`
    - `node_modules/rollup/dist/bin/rollup`
    - `node_modules/semver/bin/semver.js`
    - `node_modules/typescript/bin/tsc`
    - `node_modules/typescript/bin/tsserver`
    - `node_modules/vite/bin/openChrome.applescript`
    - `node_modules/vite/bin/vite.js`
    - `node_modules/vite/node_modules/resolve/bin/resolve`
  - 12 TUnit generated filename entries (8 `extra` — 4 stale GUID files from the prior build plus 4 newly generated — and 4 `missing` stock GUID files).

## Cause in source

### Fault 1 (build engine): `BuildEngine.Clear` deletes files inside gitignored directories without removing empty directories
1. On the second (`Again`) build, `DebugEnsureNodeEnv` does not run `npm install` because `ClientApp/node_modules` already exists, so the engine classifies all 4,522 files written by `npm install` on build 1 as `record.Leftovers`.
2. In `worker/src/Engine/BuildEngine.cs:367-375`, seeing `record.Leftovers.Length > 0`, `Execute` calls `Clear(record, order.Root)` and retries the targets (`from empty folders`).
3. In `worker/src/Engine/BuildEngine.cs:577-583`, `Clear` filters outputs through `GeneratedFiles.Among(...)` (`worker/src/Engine/GeneratedFiles.cs:11-31`, which matches everything ignored by `git check-ignore`, including `ClientApp/node_modules/**`) and deletes every file with `File.Delete(path)`, **leaving the empty `ClientApp/node_modules/` directory tree intact**.
4. When targets re-run on line 375 (and again on the subsequent `Edit` build), MSBuild evaluates `Condition=" '$(Configuration)' == 'Debug' And !Exists('$(SpaRoot)node_modules') "` (`Src/CSharpier.Playground/CSharpier.Playground.csproj:34`) as **false** because the empty `node_modules` directory still exists. `npm install` never re-runs, leaving the entire `node_modules` tree empty (surfaced as 14 missing `node_modules/*/bin/*` files by `Trees.IsOutput`).

### Fault 2 (comparison harness): unmasked 32-hex GUID filenames from `TUnit.Core.SourceGenerator`
In `engine/proof/Trees.cs:35` and `engine/proof/Trees.cs:45`, `Random()` matches `\b[a-z0-9]{10}\b` but not 32-hex-character GUIDs (`[0-9a-f]{32}`), so the 4 `Dynamic-*-<guid>.Generated.cs` files that already vary between two clean stock builds remain unmasked. This accounts for the `8` differences on first build and worktree (and `12` of the `26` on edit, where incremental compilation also leaves the prior build's 4 GUID files alongside the new 4) and triggers 18 extra stock rebuilds.
