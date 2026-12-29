# Differential tests

A program is compiled to IL once, then to native code twice: by the published ILC and by the ILC under test.
Both executables run in the same environment, and stdout, stderr with stack traces and the exit code or signal must be equal.

    mise run direct:check                              quick set
    mise run direct:check -- --all                     everything
    mise run direct:check -- --filter regex            programs whose name, or a test in them, contains the text; an exact program name means only that one
    mise run direct:check -- --gcstress                the same under a constantly compacting collector
    mise run direct:check -- bisect <program> [test]   the method that breaks a program
    mise run direct:check -- planted                   proves that wrong code is noticed
    mise run direct:check -- proven                    proves that the verified checker of register allocation guards the program
    mise run direct:check -- limits                    proves that the process limit holds
    mise run direct:check -- learn                     tests that stock itself does not repeat
    mise run direct:check -- skipped                   runtime projects left out, each with its reason

`--ilc <folder>` names the compiler, `--mode ryujit` runs it without the direct code generator, `--mode mixed` gives half of the methods to each, so that every calling convention is tried from both sides, `--save` writes `direct/results/check*.tsv` with a passport.
`--prove` asks the [verified checker](../../verified/regalloc/README.md) about every method; a method that it refuses is compiled by RyuJIT and fails the check.

## Corpus

- `programs/`: our own programs. A folder with a `.csproj` is published as a whole; `aspnet` serves requests it sends to itself, `opensource` runs Jint, Markdig, Scriban, YamlDotNet and System.CommandLine at exact package versions.
- `lib/Fuzz.cs`: random programs, the same text for the same number. `--fuzz 100-300` runs only the programs with these numbers.
- The dotnet/runtime test tree at the commit of the SDK, fetched into `artifacts`, merged into programs of up to 400 tests.

## What counts

A program that the compiler refuses with "not supported by the direct compiler" is counted as a refusal, never as a pass.
A test that differs is run again; if it matches then, it is reported as unstable, and the check still fails.
A program that the published ILC cannot build is named and counted as skipped; the others go on. Put the project that breaks it into `breakers.tsv`.
An own program that dies in stock counts as a failure unless it says `//:dies`: equal crashes prove nothing about the lines after them.
Tests that stock itself does not repeat are listed in `excluded.tsv` with a reason. If a test differs and is not listed, stock runs again: when it contradicts its own output, only the exit code is compared and the test is counted as `varies`. A test is run alone by both sides, and must match completely there, when earlier tests in the same process disturb it: it ran out of time in their heap, or the only difference is where lines of the finalizer thread landed.

Two things are normalised before the comparison: the `+ 0x…` offset at the end of a stack frame, and the paths of the working folder and of the executable.
If only the set of stack frames differs, because the compilers inline different calls, the stack must be a subsequence of the full stack from a stock build without optimisation. Such tests are counted separately.

## Contract with the compiler

| Variable | Meaning |
|---|---|
| `SFAH_DIRECT_JIT=1` | use the direct code generator |
| `SFAH_DIRECT_ONLY=<lo>-<hi>` | only methods whose name hash is in this inclusive hexadecimal range; `00000001-00000000` means none; `@async` means only methods with the async calling convention, `@sync` only the others |
| `SFAH_DIRECT_LOG=<file>` | one line per method: hash, `ours` or `fallback`, reason, name, separated by tabs |
| `SFAH_DIRECT_PROVE=1` | ask the verified checker about every method; a refused one is a `fallback` in the log and a line in stderr |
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

## Edits

    dotnet run --file direct/tests/edit.cs                                 the resident process against clean builds
    dotnet run --file direct/tests/edit.cs -- --filter text --part 1/3     some of the edits
    dotnet run --file direct/tests/edit.cs -- --lines                      the same for a program with line numbers in stack traces
    dotnet run --file direct/tests/edit.cs -- --planted                    proves that wrong updates are noticed

`edit/` holds a program of two projects and a list of edits. After every edit the program is built by the resident process and from the start by the same compiler; the executable, the messages and the exit code must be equal. Each line of the output says whether the edit was updated in place or why it needed a full build; an edit that should be updated and is not counts as a failure too.
`--planted` builds the compiler with one deliberate mistake at a time and requires the check to notice it.
`--ilc <folder>` names the compiler; the default is the one from `mise run direct:build`.

`dotnet run --file direct/measure-edits.cs` measures the time of an edit on the programs of `mise run direct:measure` and writes `direct/results/edit.tsv` with a passport.

## Register allocation

    dotnet run --file direct/tests/trace/trace.cs -- run <project>/obj/Release/net11.0/linux-x64/native/<name>.ilc.rsp

Compiles a published program twice with `SFAH_DIRECT_TRACE`, compares the files byte by byte and replays the register allocation of every method from the files alone: each use must find its value where the allocation says it is. Then one move per method is spoiled in a copy, and the replay must notice it. The format is in [direct/README.md](../README.md).
