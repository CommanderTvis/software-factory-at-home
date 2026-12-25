# Different diagnostics

The answer of `sfah check` is compared with: sfah check --no-cache. SDK 11.0.100, seed 6000. Found by the fuzzer, simplified by hand.

What happened: a generator from the same solution with an error inside a method has a reference assembly but no real one. A dependent project was skipped only without a reference assembly, so it was checked with the old generator from `bin`, or got an extra error CS0006 when there was none. The answer was red in both cases.

Fixed: `SolutionRunner` skips the dependent project when the generator has no real assembly. Test: `projects_wait_for_a_generator_with_an_error_in_a_method_body` in `tests/e2e.rs`. The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

1. worktree 0, build: dotnet build
2. worktree 0, body: literal: Gen.cs: the expression does not compile

## Difference

```
missing: error CS0006: Metadata file 'Gen/bin/Debug/net11.0/Gen.dll' could not be found
```
