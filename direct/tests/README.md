# Differential tests

A program is compiled to IL once, then to native code twice: by the published ILC and by the ILC under test.
Both executables run in the same environment, and stdout, stderr with stack traces and the exit code or signal must be equal.

    mise run direct:check                              quick set
    mise run direct:check -- --all                     everything
    mise run direct:check -- --filter regex            programs whose name, or a test in them, contains the text; an exact program name means only that one
    mise run direct:check -- --gcstress                the same under a constantly compacting collector
    mise run direct:check -- bisect <program> [test]   the method that breaks a program
    mise run direct:check -- planted                   proves that wrong code is noticed
    mise run direct:check -- limits                    proves that the process limit holds
    mise run direct:check -- learn                     tests that stock itself does not repeat
    mise run direct:check -- skipped                   runtime projects left out, each with its reason

`--ilc <folder>` names the compiler, `--mode ryujit` runs it without the direct code generator, `--save` writes `direct/results/check*.tsv` with a passport.

## Corpus

- `programs/`: our own programs. A folder with a `.csproj` is published as a whole; `aspnet` serves requests it sends to itself, `opensource` runs Jint, Markdig, Scriban, YamlDotNet and System.CommandLine at exact package versions.
- `lib/Fuzz.cs`: random programs, the same text for the same number.
- The dotnet/runtime test tree at the commit of the SDK, fetched into `artifacts`, merged into programs of up to 400 tests.

## What counts

A program that the compiler refuses with "not supported by the direct compiler" is counted as a refusal, never as a pass.
A test that differs is run again; if it matches then, it is reported as unstable, and the check still fails.
A program that the published ILC cannot build is named and counted as skipped; the others go on. Put the project that breaks it into `breakers.tsv`.
An own program that dies in stock counts as a failure unless it says `//:dies`: equal crashes prove nothing about the lines after them.
Tests that stock itself does not repeat are listed in `excluded.tsv` with a reason.

Two things are normalised before the comparison: the `+ 0x…` offset at the end of a stack frame, and the paths of the working folder and of the executable.
If only the set of stack frames differs, because the compilers inline different calls, the stack must be a subsequence of the full stack from a stock build without optimisation. Such tests are counted separately.

## Contract with the compiler

| Variable | Meaning |
|---|---|
| `SFAH_DIRECT_JIT=1` | use the direct code generator |
| `SFAH_DIRECT_ONLY=<lo>-<hi>` | only methods whose name hash is in this inclusive hexadecimal range; `00000001-00000000` means none |
| `SFAH_DIRECT_LOG=<file>` | one line per method: hash, `ours` or `fallback`, reason, name, separated by tabs |
| `SFAH_DIRECT_LINK=<file>` | with `--link direct`: the link arguments of the stock publish; the compiler writes the executable to `-o` |

## Limits

Every program runs in its own pids cgroup of 400 processes and threads, because some runtime tests restart their own executable.
Without that cgroup nothing is started. A run that reaches the limit never counts as equal.

## Vectors

    dotnet run --file direct/tests/vectors/vectors.cs                     everything
    dotnet run --file direct/tests/vectors/vectors.cs -- Vector128 X86    some of Math, Vector128, Vector, Vector64, Vector256, X86
    dotnet run --file direct/tests/vectors/vectors.cs -- run              the direct generator again, without a new stock publish

The public static methods of these classes are listed by reflection and written into one program, which calls each of them on NaN, signed zeros, limits, shift counts and indices out of range, unaligned addresses and random bits. One line of output is one method and the hash of its answers.
`Calls.cs.txt` holds the hand-written part: vectors in arguments, fields, loops, handlers, and shuffles with constant indices.
The direct compiler must be built first (`mise run direct:build -- dev`).
