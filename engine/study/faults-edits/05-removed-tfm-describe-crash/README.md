# Removing a TargetFramework crashes BuildEngine.Describe with FileNotFoundException

- Base commit: `fe10cb029c523653623488e330317fbc87e3b00c`
- Project: minimal single-project repo with `<GenerateDocumentationFile>true</GenerateDocumentationFile>` switching `<TargetFrameworks>net10.0;net11.0</TargetFrameworks>` -> `<TargetFramework>net11.0</TargetFramework>`
- SDKs: `11.0.100` (and `10.0.404` with `net10.0;netstandard2.0` -> `net10.0`)

## Exact command

```bash
env -u DOTNET_ROOT ./scripts/mise exec -- dotnet run --file engine/study/faults-edits/05-removed-tfm-describe-crash/repro.cs -- --sdk 11.0.100
```

## What stock gives

Two clean stock builds after switching from `<TargetFrameworks>net10.0;net11.0</TargetFrameworks>` to `<TargetFramework>net11.0</TargetFramework>` succeed cleanly without errors.

## What Software Factory at Home gives

After the engine triggers a rebuild from empty folders (or after `obj/Debug/net10.0/` is removed), `BuildEngine.Describe` throws `System.IO.FileNotFoundException: Could not load the file '.../obj/Debug/net10.0/App.GlobalUsings.g.cs'` and falls back to stock `dotnet build`:

```
sfah: the engine did not build this, dotnet build does: System.IO.FileNotFoundException: Could not load the file '.../Core/obj/Debug/net10.0/Core.GlobalUsings.g.cs'.
   at Sfah.Worker.FileHashes.Get(String)
   at Sfah.Worker.IncludedFiles.Get(CSharpCommandLineArguments, CheckedFiles)
   at Sfah.Worker.CompilerHost.IncludedFiles(String[], String)
   at Sfah.Worker.Engine.BuildEngine.Describe(...)
```

## Cause

`BuildEngine.Describe` in `worker/src/Engine/BuildEngine.cs` (lines 470-476) copies every entry from `earlier?.Compilations` into `compilations` without filtering out assemblies from removed target frameworks or projects, then calls `_compiler.IncludedFiles(one.Args, one.Directory)` on all of them. When `<GenerateDocumentationFile>true</GenerateDocumentationFile>` is enabled (`worker/src/IncludedFiles.cs:35-41`), `IncludedFiles.Get` calls `FileHashes.Get` on every source file of the stale removed TFM (such as `obj/Debug/net10.0/App.GlobalUsings.g.cs`), throwing `FileNotFoundException`.
