# False green

The answer of `sfah check` is compared with: stock csc. SDK 11.0.100, the same on 10.0.404. Found by the fuzzer (SDK 10.0.404, seed 7201, edit 994), simplified by hand.

What happened: a generator produced code with a syntax error. `dotnet build` failed, while `sfah check` answered "no errors" with exit code 0, with and without the cache. Parse errors were collected before the generators ran.

Fixed together with deep reuse: `ProjectCheck.Report` adds the parse errors of generated files after the declarations, as `csc` does, and a check by a root gives way to the full one for such files. Test: `syntax_error_in_a_generated_file_is_reported` in `tests/e2e.rs`. The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Difference

```
missing: {root}/App/obj/Debug/net11.0/Gen/Gen/Made.cs(1,13): error CS1022: Type or namespace definition, or end-of-file expected
```
