# Adding a satellite .resx leaves *.deps.json stale (matches stock incremental)

- Base commit: `fe10cb029c523653623488e330317fbc87e3b00c`
- Project: minimal single-project repo (`Core.csproj`, `Strings.resx`, `Strings.de.resx`, then adding `Strings.fr.resx`)
- SDKs: `11.0.100` (check `10.0.404` run for confirmation)

## Exact command

```bash
env -u DOTNET_ROOT ./scripts/mise exec -- dotnet run --file engine/study/faults-edits/04-new-satellite-resx-deps-json/repro.cs -- --sdk 11.0.100
```

## What clean stock gives

Two clean stock builds after adding `Strings.fr.resx` both include `"fr/Core.resources.dll": { "locale": "fr" }` in `Core.deps.json` (and in dependent projects' `*.deps.json`).

## What Software Factory at Home gives

`fr/Core.resources.dll` is built and placed in `bin/Debug/net11.0/fr/`, but `Core.deps.json` omits `fr/Core.resources.dll`.

## Comparison with stock incremental `dotnet build`

Stock incremental `dotnet build` produces the exact same stale `Core.deps.json` without `fr/Core.resources.dll`. MSBuild's `GenerateBuildDependencyFile` skips rewriting `*.deps.json` when a new satellite culture `.resx` is added incrementally. The engine runs targets through MSBuild and inherits this behavior.
