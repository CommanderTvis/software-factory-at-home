# How `sfah test` gets from an edit to a test result

The contract is one step of an agent: change the code, build what the chosen tests need, run them, answer. This page says where the time of that step goes, how the command is built and what it hands to MSBuild.

## Where the time goes

The numbers are in [test-command-times.md](test-command-times.md). After an edit of one method the largest part is the test host itself. Of the build, compiling the edited project in full takes most, with or without MSBuild; the rest is what MSBuild does around the compiler. So a build that skips MSBuild and still compiles in full can be about as fast as the compiler, and only reuse of method bodies could bring it below that.

## The parts

- The command (`src/test.rs`) starts a job and shows its output. The job is a process of its own, so it survives the command when the deadline comes.
- The build step has one contract: a project, a configuration and a worktree go in; complete output folders come out, or the errors of the compiler, or a refusal with a reason. `worker/src/Outputs` implements it for ordinary cases. Another engine can take its place.
- After a refusal the job runs `dotnet build` and records it. The next request is answered from the record.
- The runner starts the tests of the finished assemblies directly.

## The record of a build

A logger inside MSBuild writes down every task with its inputs, and a target writes down the command line of each compilation. From this the worker knows where every file of an output folder came from: the compiler wrote it, a `Copy` task copied it from a known file, or a task of the SDK wrote it as text.

After an edit the worker compiles the projects whose inputs changed, in the order of their references, and repeats the copies whose source changed. Satellite assemblies with translations are compiled the same way. A dependent project whose references did not change keeps its assembly, because the reference assembly is an input and the assembly itself is not.

A new or deleted source file is followed without MSBuild when the project lists its sources by a pattern. MSBuild sorts the files of a pattern by name without regard to case, and the order decides the bytes of the assembly, so the worker puts the file in that place. If the recorded list is not sorted this way, only MSBuild knows the order and it is asked.

## Answer before the analyzers finish

The compiler writes the files as soon as they are ready, while analyzers are still working, and the tests start on them. After an edit inside a method the analyzers repeat only what the edit can affect. An error from an analyzer stops the tests, and the answer is "errors in the code". Until the verdict is in, the assemblies carry the year 2000 as their time, so that an ordinary build compiles them again if the daemon dies in between.

## File times

MSBuild compares the times of files, not their content. An assembly that is already right but older than an edited input gets a new time, and copies made by one answer share one moment. So a later `dotnet build` compiles nothing again and trusts nothing stale. `scripts/test-outputs.cs` checks this after random edits.

## Files the build puts among the sources

A target of a package may copy files into a project folder: Orchard Core gets its translations this way. Such a copy is a product of the build. The worker lists the worktree right before the ordinary build that it records, and a copy that was not there yet does not count as a source: when it is missing, it is copied again. A copy that was already there was visible to the patterns of the project files, so its removal is a question for MSBuild.

## A second worktree

A record serves another worktree only if the same settings lie above both: a worktree inside the main repository also gets the `.editorconfig` and the `Directory.Build` files of that repository, unless its own file cancels them.

Files are written, never linked. A hard link or a shared file would let a tool that writes in place, such as a coverage tool that instruments an assembly in `bin`, change the other worktree. Assemblies and PDB files without a path inside are written from the cache by content; the others are rewritten by `worker/src/Relocation`. A copy-on-write clone would be as safe as a copy, but the time is not spent on copying: it goes to the source generators, which must run again, and to the rewriting.

## What is handed to MSBuild

The rule has no list of packages. The record is not used, and an ordinary build runs, when

- a project file, an imported file or the environment variables they mention changed;
- a file appeared or vanished that MSBuild might put on a list other than the sources: a Razor page, a content file, a file in `wwwroot`;
- a file read by a task other than the compiler or `Copy` changed: a `.resx`, a file in `wwwroot`, a `.proto`, a tool's configuration;
- something changed an assembly after the compiler (Fody, the XAML compiler of Avalonia), and that project, a project below it or any file that no compiler reads changed;
- a copy differs from its source, or an assembly in `obj` is not the one the compiler wrote and no step of the build names it as its input;
- a task that is not on the short list of known SDK readers takes a compiled assembly or a source file as input;
- a file in the output folders was written by nobody MSBuild knows about while the build ran code of its own;
- the project is compiled a second time with properties of its own, for example by an `MSBuild` task in a target.

What a step after the compiler did, only MSBuild can repeat. But the finished assembly stays right while nothing the step could read has changed, so an edit in the tests, or in any project above, does not need MSBuild. Each worktree gets its first finished assembly from its own `dotnet build`.

An edited Razor page, `appsettings.json` or another content file does not need MSBuild. The SDK shows them to the task that defines static web assets, but the task opens only the files it accepts, and names them in its result.

The commit is an input too: SourceLink and the version attribute contain it. After a new commit the worker writes the new hash itself, unless a task from outside the SDK could have read it. Whether it could is decided from the code of the task: every type it reaches is searched for a started process, native code or a path into `.git`.

Every refusal has a reason. It is printed, and counted in `logs/tests.tsv`. How many real projects are refused is in [test-command-times.md](test-command-times.md).

## How the tests start

A VSTest project starts through the `vstest.console` of the SDK with the settings, the filter and the logger of `dotnet test`. An application of Microsoft.Testing.Platform is started directly, with the environment and the folder that `dotnet test` gives it and with the arguments and variables of its launch profile. `dotnet test --no-build` starts the tests when the project collects coverage, when its launch profile runs something else than the project, or when the application itself looks who started it: xUnit v3 without `UseMicrosoftTestingPlatformRunner` runs a different runner, with other options and exit codes, unless `dotnet test` is the caller. The build before it is still made without MSBuild.

A filter that matches nothing is exit code 2, although `dotnet test` calls it a success: an agent that mistyped a name must not read "passed".

## The deadline

The command answers before the deadline (`--deadline`, 110 seconds by default, or 10 less than `BASH_DEFAULT_TIMEOUT_MS`, at most 240). If the work is not done, the exit code is 4 and the text says that this is not a result. The work goes on, and the same command picks it up. If a file changed in between, the run starts again. Every such answer is counted in `logs/tests.tsv`.
