# How `sfah test` gets from an edit to a test result

The contract is one step of an agent: change the code, build what the chosen tests need, run them, answer. This page says where the time of that step goes, how the command is built and what it hands to MSBuild.

## Where the time goes

Measured by hand once on nopCommerce, `src/Tests/Nop.Tests`, 6 projects, 4 cores, to decide what to build. The measurements with passports are made by `profiling/tests.cs`.

| Step after an edit of one method in `Nop.Services` | Seconds |
|---|---|
| `dotnet build --no-restore` with warm MSBuild nodes and a warm compiler server | 5.2 |
| of it the compiler, with analyzers | 3.6 |
| of it everything else in MSBuild | 1.6 |
| the test host for one test (the suite installs a shop into SQLite first) | 11 |
| the same compilation in the warm worker, with analyzers / without | 3.6 / 2.9 |
| `sfah check` of the same edit | 0.24 |

The compilation without analyzers, by stage: generators 0.08 s, declarations 0.1 s, method bodies 1.45 s (5.5 CPU seconds), writing the assembly, the PDB and the reference assembly 0.6–1.0 s. So a build that skips MSBuild and still compiles in full needs about 3 s, and only reuse of method bodies can bring it near 1 s.

## The parts

- The command (`src/test.rs`) starts a job and shows its output. The job is a process of its own, so it survives the command when the deadline comes.
- The build step has one contract: a project, a configuration and a worktree go in; complete output folders come out, or the errors of the compiler, or a refusal with a reason. `worker/src/Outputs` implements it for ordinary cases. Another engine can take its place.
- After a refusal the job runs `dotnet build` and records it. The next request is answered from the record.
- The runner starts the tests of the finished assemblies directly.

## The record of a build

A logger inside MSBuild writes down every task with its inputs, and a target writes down the command line of each compilation. From this the worker knows where every file of an output folder came from: the compiler wrote it, a `Copy` task copied it from a known file, or a task of the SDK wrote it as text.

After an edit the worker compiles the projects whose inputs changed, in the order of their references, and repeats the copies whose source changed. It does not know what any target is for, and it does not need to.

## What is handed to MSBuild

The rule has no list of packages. The record is not used, and an ordinary build runs, when

- a project file, an imported file or the environment variables they mention changed, or a file appeared that MSBuild might put on a list other than the sources;
- a file read by a task other than the compiler or `Copy` changed: a resource, a `.proto`, a tool's configuration;
- the assembly in `obj` is not the one the compiler wrote, or a copy differs from its source: something processed it afterwards;
- a task that is not on the short list of known SDK readers takes a compiled assembly or a source file as input;
- a task from outside the SDK that MSBuild would run on every build wrote a file.

Every refusal has a reason. It is printed, and counted in `cache/outputs/refusals.tsv`.
