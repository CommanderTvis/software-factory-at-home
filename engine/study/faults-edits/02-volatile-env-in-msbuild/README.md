# Volatile environment variable read by MSBuild is ignored

- Base commit: `fe10cb029c523653623488e330317fbc87e3b00c`
- Project: minimal single-project repo (`Directory.Build.props`, `App.csproj`, `Program.cs`)
- SDKs: `11.0.100` (check `10.0.404` run for confirmation)

## Exact command

```bash
env -u DOTNET_ROOT ./scripts/mise exec -- dotnet run --file engine/study/faults-edits/02-volatile-env-in-msbuild/repro.cs -- --sdk 11.0.100
```

## What stock gives

Two clean stock builds with `TERM=zoo-loud` both emit `term-loud` in `App.dll`.

## What Software Factory at Home gives

After building with `TERM=xterm`, building again with `TERM=zoo-loud` prints `nothing changed` in 0.01 s and leaves `term-plain` in `App.dll`.

## Cause

`EnvironmentKey.Of` in `worker/src/Engine/EnvironmentKey.cs` (lines 13-25 and 45-53) strips `Volatile` variables (such as `TERM`, `COLORTERM`, `AI_AGENT`, `CLAUDECODE`, `MISE_PROJECT_ROOT`) and `Sessions` prefixes (`CLAUDE_`, `CODEX_`, `CURSOR_`, `GEMINI_CLI_`, `CCR_`, `__MISE_`, `DIRENV_`, `VSCODE_`) from the record key. `EnvironmentKey.Mentioned` is only called for `Exec` commands in `worker/src/Engine/Commands.cs` (line 117), never for MSBuild properties or conditions.
