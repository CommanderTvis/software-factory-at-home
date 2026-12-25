# False green

The answer of `sfah check` is compared with: stock csc. SDK 11.0.100, the same on 10.0.404. Found by the fuzzer (SDK 10.0.404, seed 7201, edit 994), simplified by hand.

A generator produced code with a syntax error. `dotnet build` fails, while `sfah check` answers «ошибок нет» (no errors) with exit code 0, with and without the cache.

The cause is in `worker/src/RoslynCompiler.cs`. `CheckFrontend` collects parse errors before the generators run, when their files do not exist yet. In `csc` they are added by `CompileMethods`: it asks for parse errors once more together with the declarations, but here `MethodCompiler` is called directly instead.

The fix is next to this file, in `fix.patch`. The full check reports errors in generated files and leaves no base for edits, and the edit path in `IncrementalChecks.cs` gives way to the full check for such files. With it the case does not reproduce. The patch is not applied to the worker: `RoslynCompiler.cs` is not among the files of this task.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Difference

```
missing: {root}/App/obj/Debug/net11.0/Gen/Gen/Made.cs(1,13): error CS1022: Type or namespace definition, or end-of-file expected
```
