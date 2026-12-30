# How Software Factory at Home works

Described from the code. The contract is `BLUEPRINT.md`.

## Who is who

One binary, `sfah`, is the CLI, the background daemon, the `csc` stand-in (`sfah-csc`), the `dotnet`, `gradle` and `java` front-ends in `~/.sfah/front`, and the native client for Gradle.

On every check, C# build or test request, `sfah` talks to the daemon and starts it if necessary. There is one daemon per user and build of Software Factory at Home. It starts a C# worker for each supported `.NET` SDK version (`10.0.404` and `11.0.100`), a Java worker for standalone Kotlin checks, and the experimental Maven dependency service, watching the common memory and core budget while knowing nothing about C# or Kotlin. A C# worker hosts the patched Roslyn of the SDK that `dotnet` selects in the project folder: a NativeAOT executable on all five release platforms (`linux-x64`, `linux-arm64`, `macos-arm64`, `windows-x64`, `windows-arm64`), with a `.NET` runtime helper or fallback where native code cannot run (see "Native code"). All worktrees that use the same SDK share one worker. Gradle builds run in one shared Gradle daemon per Gradle version under `~/.sfah/gradle`.

For `sfah check`, the C# worker gets the `csc` arguments from MSBuild (a design-time build) and stores them as the plan of the solution. When project files or the set of files in a worktree change, the plan is updated only for the affected projects; the next section covers this. Assembly attributes are stored in the plan without the commit hash and without foreign paths, and the check does not touch the file in `obj`. Assemblies that an MSBuild target put into `obj` and added to the references are stored in the shared cache: a new worktree does not have them yet. Projects are checked in dependency order: instead of a built DLL, a dependent project gets a reference assembly computed on the spot. That is why `sfah check` needs no build.

## How the plan is updated

While MSBuild plans a project, the `CollectInputs` task records next to the arguments how it selects files: `Compile` items and other globs with properties already expanded, imported files, paths from `Exists` conditions, globs inside targets. From this record the worker repeats the selection of sources itself and compares it with the arguments MSBuild reported. The model is trusted only if everything matched.

After files change, the worker takes the most similar plan of the same solution from the cache and decides for every project:

- A `.cs` file was added, deleted or moved, and the model is certain whose source it becomes. The arguments change without MSBuild.
- The change does not concern the project. It stays as it was.
- In all other cases MSBuild plans the project: the solution gets a temporary `.slnf` filter with only such projects. Projects that depend on them are planned afterwards only if what they see has changed: outputs, references or the description for NuGet.

There is no certainty if a name differs from a glob only in case, a source is added twice, `Compile` is defined by transforming another list, the file is named in the project file, there is an `.editorconfig` next to it that has not been taken into account yet, or the project creates code in MSBuild targets. A `Directory.Build.*` or `Directory.Packages.props` file affects the projects that import it, and a new one affects all projects below its folder. A change of the solution, `global.json`, `nuget.config` or `.rsp` requires planning everything, as does an edit that affects more than two thirds of the projects.

MSBuild does not promise an order of files within a glob, and every worktree has its own. In the plan they are sorted alphabetically, so an updated plan equals a new one. A plan with MSBuild errors must not be updated, and the result of a partial run with an error is not saved. Neither is a plan if files changed while MSBuild was running.

Folders whose name starts with a dot are not in the file list, nor is `node_modules` in projects with a web SDK: by default MSBuild does not compile them. If a project does take sources from there, a new file in such a folder goes unnoticed until `sfah check --no-cache`.

`sfah check -v` says where the plan came from and which projects MSBuild was asked about. With `SFAH_VERIFY_INCREMENTAL=1` every updated plan is compared with a full one that MSBuild makes anew. `mise run test:plans` uses this to check random file operations on a pinned open solution.

## What is shared

| What | Where | Key |
|---|---|---|
| MSBuild plans | disk | project files, the list of files relative to the root and the content of code generation inputs. Projects inside a plan are stored by content, so similar plans take almost no space |
| project results and reference assemblies | disk | all inputs of the compilation and the compiler version |
| builds of another worktree | disk | the same inputs with marks in place of the root and the commit hash |
| framework and package metadata | worker memory | content of the DLL |
| syntax trees | worker memory | content of the file and parse options |
| roots: projects checked in full | worker memory, and a copy on disk for the next worker | the project, and among its roots the one with the fewest differences |

In keys the worktree root is replaced with a mark, so identical files in two worktrees give one key. An untouched project in a new worktree is taken from disk without compiling. Only green results go to disk.

A documentation comment with an `<include>` element makes the compiler read a file that its arguments do not name. Such elements are found in the syntax tree, and only when the project produces documentation. The files they lead to, and the places where a file was looked for and not found, belong to the inputs: they are part of the result key, and a root serves only worktrees where they are the same. The names in them count as names used by the source file.

Some packages write the project path into `[assembly: AssemblyMetadata]`, so the reference assembly of a changed project differs in every worktree. For such an assembly the worker also remembers a hash of the same assembly with the worktree root replaced inside this attribute. The answer of a dependent project is stored under a second key made of these hashes, and another worktree can take it. The compiler never reads this attribute from a reference, but a generator or a suppressor can. So the second key is used only for a green full check during which nobody asked for the attributes of these assemblies (Roslyn loads them on first use, which is visible) and only if no generator refers to members that read a reference in another way: its path, its raw metadata or a compilation of its own. An answer that names the worktree or one of these assemblies stays in its worktree. A path in any other place, such as a constant, keeps the assemblies different. The project that contains the attribute is still checked in every worktree.

## Root and differences

A root is a project after a full check: the Roslyn compilation, the diagnostics before filtering, and a list of what the method bodies of each file looked up (recorded by a Roslyn patch). A worktree is described as the root plus differences, always relative to the root and not to another worktree. How the overlay works and what it cannot share is described in [reuse.md](reuse.md).

When a project has no ready result, the worker compares the hashes of its files, its references and options with the roots of this project and takes the closest one. Configuration, preprocessor symbols, `NoWarn` and dependency versions do not prevent a match. The assembly name, signing key, base library, language version, nullable and overflow checking must be equal, otherwise almost nothing would be shared. The check runs in the paths of the root: arguments and analyzer configuration are translated into them, sources are read from the worktree, and the answer is translated back. If an author wrote the path of the root in a source file and a message repeats it, the project is checked in full instead: translating the answer would change the author's text. After the answer nothing of the worktree stays in memory except trees in the shared cache, so the next edit is again computed from the root.

The first worktree creates the root while the others wait. A new root appears when the nearest one is too far away (more than half of the files differ) or when the work repeated because of accumulated differences has cost more than a full check. Each worktree is served by one root. A root disappears when no folder uses it any more; it may outlive the folder it was checked in. When memory runs short, roots first give up the earlier results of source generators: these take up to a third of their memory, and one generator run restores them. If that is not enough, half of the roots go, starting with those that serve the fewest worktrees and have not been needed for the longest time, and only then all of them.

A new worker does not start from nothing. After the answer the worker writes each new root to `cache/roots`: the source texts, the arguments, the hashes of all references and everything the check learned about the files. The next worker parses the sources again, takes the diagnostics and the lists of lookups from the record, and binds only what has changed since. A record names the compiler, the worker, the runtime and the language of the messages in its key and carries a hash of its content. A damaged record, a missing reference or a doubt of any kind means a full check. The signing key and the included documentation are taken from the worktree that asks: their hashes are part of the name of the record, so they are the same. The file appears by renaming, so a worker killed in the middle leaves the old record or none. `sfah check --no-cache` neither reads nor writes records. They are deleted after 30 days without use or when they take more than 2 GB.

If the differences cannot be applied to the root, the project is checked in full. The user sees only the time; `sfah status` shows the reason. Common reasons: errors in the declarations of the root, changed global usings or assembly attributes, differences that affect more than half of the files.

## What an edit costs

When bodies change, the changed files and the other parts of their `partial` types are bound again. The reference assembly is the same, so dependent projects come from the cache. When members, types, constants, the set of files or a dependency version change, files that mention the changed names and derived types are bound as well. In that case a temporary compilation builds the reference assembly, and dependent projects get a new key. `NoWarn` and warning levels require no binding.

Work that only later checks need waits until the answer has been given: the reference assembly of a project nobody references, the result on disk and the record of the root. It runs on one thread while no check is active, or after 10 seconds at the latest. A check that needs a result still waiting there finishes it itself. `sfah stop` or a crash right after an answer can lose this work, and then the next check repeats it. While it runs, the project is marked as running, so if it crashes the worker, the project goes to the stock `csc` next time.

The worker assemblies for the `.NET` runtime are shipped precompiled with `crossgen2` (`scripts/lib/Precompile.cs`), and dynamic PGO is off. What each of these settings costs is in [first-check.md](first-check.md).

On the `.NET` runtime (in the helper or fallback worker), analyzer folders whose assemblies need nothing from other folders get one loader across all projects, so each generator is loaded and compiled by the JIT once per worker. Folders that take assemblies from each other stay together in one loader, which resolves names as `csc` does.

Generators run on every check, and the files they changed are part of the differences too. Generators and suppressors see trees with the parse options of their own worktree. A file with interceptors and the file whose call it intercepts are checked together. If an analyzer failed to load, the root remembers it, and every worktree gets the message with its own paths. A generator that reads the disk by itself through the path of a source sees the files of the root.

Roslyn runs generators on one thread and walks the files for them one by one. A generator that asks what every call means, as many interceptors do, binds every method body with a call on that thread, on every check. When the worker sees three files in a row bound this way, it binds the bodies of the next files ahead on free cores (`worker/src/ModelsAhead.cs`), up to 400,000 characters ahead. The code of the generator still runs on its own thread and in the same order as in `csc`, and it gets the same answers, only sooner. The bodies are bound again for diagnostics, as in `csc`: by then the compilation contains the generated files, and a call can mean something else. With `SFAH_VERIFY_INCREMENTAL=1` an edit check binds ahead at once and the full check it is compared with never does.

## Analyzers

A check that passes the compiler then runs the analyzers, unless the project has none besides suppressors. This second pass is the stock `csc` pipeline inside the worker: the same driver, analyzers, suppressors, severities and `TreatWarningsAsErrors`, in the paths of the asking worktree, with the files it writes thrown away. Its diagnostics replace those of the compiler pass, so the answer is the one `csc` gives for these arguments. `RunAnalyzers=false` reaches the pass as `/skipanalyzers`. Declaration and syntax errors stop it before the analyzers, as in `csc`; errors in method bodies do not.

A project is answered from the cache only when none of its inputs changed, and the inputs include the analyzer assemblies, `.editorconfig` files and additional files. Another worktree can take such an answer. After an edit that touches only method bodies the diagnostics of the other files are reused.

An analyzer is arbitrary code, and Roslyn does not say what a callback read. Patch `0006` adds an observer to the analyzer driver. During a full pass it records, for each analyzer, its diagnostics and the files whose syntax or symbol locations it read outside the file or symbol it was called for. Reads that the compiler makes to answer a question about a symbol do not count: what they return is part of the declarations. The record is stored next to the answers, in memory and on disk, under a key made of the compiler arguments, references, analyzers, settings, and a hash of every file without its method bodies, whitespace and ordinary comments.

If the next check has the same key, the edit changed no symbol, and each analyzer repeats the least it can:

| What the analyzer does | What is repeated |
|---|---|
| no action at the end of the compilation or for a whole namespace | the edited files and the other parts of their partial types |
| it read an edited file while working on another one, or its message points there | the whole project |
| an action at the end that saw only symbols | nothing |
| an action at the end after seeing method bodies | the whole project |

Declarations are built again for the project, so an analyzer always sees real symbols. Suppressors run on every check, because they look at the code themselves. An analyzer that crashed, a message that cannot be stored, a changed declaration, setting, reference or analyzer lead to a full pass. With `SFAH_VERIFY_INCREMENTAL=1` every such answer is compared with a full pass.

Some analyzers fall into the last row and yet cannot be affected by most edits. `worker/src/Analysis/Reviewed.cs` lists six of them, chosen because a profile showed their cost, with the reason found in their source and the commits of the builds that were read. A different build of the same analyzer is treated like any other.

The LoggerMessage generator of the SDK writes the same namespaces in another order in every process. The stored order is put back before the comparison, or a restart of the daemon would cost a full pass.

`sfah test` waits for analyzers in the same way: it takes the assembly of the compiler pass and repeats only these parts, while the tests already run.

The second key for assemblies that differ only in a path (see "What is shared") holds for this pass only if no analyzer asked for their attributes and none can read references in another way. The .NET analyzers of the SDK ask, so with them on, the dependents of such a project are checked in every worktree, and the stored diagnostics of a project that has code-style analyzers stay in the worktree that made them. An analyzer is assumed not to decide by the folder the worktree lies in, the same as a suppressor.

An analyzer or generator of the same solution is compiled by the check itself. A design-time build does not make resources, so for projects built for `netstandard` or referencing Roslyn the capture target also runs `PrepareResources`; the `.resources` files are stored with the plan, and a changed `.resx` plans the project again. What this costs and how the answers compare with `dotnet build` on real projects is in [analyzers.md](analyzers.md).

An answer with an analyzer error is not written to disk. The dependents of a failed project are still checked, so the check can report more than `dotnet build`, which stops there.

## Native code

On Linux, Windows, and macOS (x64 and arm64) the C# worker and the build engine are NativeAOT executables, one pair per SDK version (`10.0.404` and `11.0.100`). They start without the `.NET` runtime and compile nothing at run time. What that gives is measured in [native-csharp.md](native-csharp.md).

`sfah-worker-native` contains the patched Roslyn, the worker, the analyzers and generators of the SDK, and those that the SDK takes from its packages for .NET 8 and later, ILLink.RoslynAnalyzer included. Versions of one assembly have different names inside the program; the code in it sees the real name. `engine/<SDK>/MSBuild` contains MSBuild, the engine host, and the tasks and SDK resolvers of the SDK. Native code cannot load IL, so `engine/weave` rewrites the places where MSBuild loads assemblies and has the known ones compiled in. The same executable is the engine and the task node that MSBuild starts for itself.

Code that is not compiled in still needs the `.NET` runtime, and it gets one in another process:

- An analyzer, generator or suppressor from a package or a project, or a version that the SDK does not name. The native worker starts a helper, which is the same worker on the runtime, and gives it the whole compilation. The helper stops after 10 idle minutes. Splitting one compilation between two processes would mean sending syntax trees and symbols across, so the boundary goes around the project.
- A task from a package or a project, and an inline task. MSBuild reads its metadata and runs it in its own task node on the runtime. The rest of the build stays native.
- A foreign logger or SDK resolver, package validation (`ApiCompat` brings a second Roslyn), messages in a language other than English, and any failure that may come from missing code. The whole build is repeated by the engine on the runtime, and the folder stays with it while the worker lives. A repeated build can run a task a second time.

Each fallback is counted, and `sfah status` prints the count and reason under "native code" and "build engine". The `crossgen2`-precompiled assemblies for the runtime are therefore still shipped beside the native binaries.

Before the first use `sfah` runs `sfah-worker-native --probe` once and remembers the answer in `cache/native`. On a system where it does not start, for example with an older `glibc` or `musl`, both programs run on the `.NET` runtime instead. `SFAH_NATIVE=0` asks for the runtime worker explicitly. Building from source without a C/C++ linker (`SFAH_NATIVE_BUILD=0`) produces the runtime worker.

NativeAOT binaries can be built either natively on each target OS (in `ci.yml`: `native` on Ubuntu 22.04 x64/arm64, `native-macos` on macOS 15, `native-windows` on Windows Server 2025 and Windows 11 arm64) or cross-compiled from a macOS arm64 (or Linux) builder using `mise run build:native -- --rid all` and `mise run release -- --cross-native`, and user `PublishAot` projects cross-compile automatically through `~/.sfah/front/dotnet` (`src/cross/`). Details, licences, and the real-machine CI proof (`.github/workflows/cross-aot.yml`) are in [cross-compilation.md](cross-compilation.md). On nightly builds a failed `native-windows` job does not block the release: the Windows archive then ships with the `.NET` runtime worker only.

## Red result

A false error is worse than a missed one: the agent will go and repair correct code. Therefore every error found with the shared cache is confirmed without it: the types from the files with errors are bound again in a fresh compilation, and if exactly the same errors come out and no file has changed meanwhile, the answer is confirmed. Otherwise the whole project is checked again without the cache. If there are no errors without the cache, the green result is returned, the in-memory caches are dropped and the mismatch is counted in `sfah status`. A project with errors only in method bodies can become a root after confirmation. Red results are not written to disk.

An answer given by a root follows the same rule. A green one is returned at once. A red one is confirmed in the same way. If the answers differ, the full one is returned and the in-memory caches are dropped. When files changed during the check itself, the difference does not count as a mismatch, and the answer is remembered neither in the cache nor as a root, even if the earlier content has been put back by then.

Sometimes the compiler refuses without naming a reason (CS7038). One process serves thousands of compilations, and such an error can be the trace of a corrupted state of Roslyn or a generator rather than of the code. The daemon repeats the request once in a new worker. If the error remains, it is genuine, and workers are not replaced because of it in this worktree until the next green answer.

Projects that depend on a project with errors are not checked if it has no reference assembly: the output marks them as skipped.

## Pipeline and the core budget

A dependent project needs only the reference assembly, and that follows from declarations. So a project publishes its reference assembly as soon as its declarations are checked, its dependents start, and its bodies are checked next to them. If the surface did not change, the published assembly is the root's own, and dependents find their results in the cache at once. A project with errors in declarations publishes nothing and still blocks its dependents. A generator from the same solution is needed as a real assembly, so its dependents wait for its bodies.

A published assembly is provisional. When a project finishes, its dependents compare the assembly in the answer with the one they used, and if they differ (the confirming run disagreed, a file changed in between) they are checked again. Results stored meanwhile stay valid: their key contains the assembly they were built on.

The number of projects compiled at once is not fixed. The worker starts the next one while fewer cores are busy than it was given, and measures that by its own CPU time every 25 ms, only while somebody waits. All compilations share the thread pool of the process. The order is:

- the worktree with fewer running projects first, then the one served longest ago; a build counts as one project more than a check;
- inside a worktree, the project at the start of the longest remaining path, measured in files;
- bodies whose reference assembly is already published come last;
- when all cores are busy, one extra project may start for a worktree that has nothing running, so a short edit does not wait for a neighbour's cold check.

Memory limits the number too. A new project starts only if the heap after the last collection plus an estimate for it (30 MB and 0.3 MB per file) stays under two thirds of the budget. Otherwise the bodies already waiting go first. With nothing running, the next project always starts.

A stack overflow cannot be caught: it ends the worker that serves every worktree. The threads that compile, thread pool threads included, get a 64 MB stack, so nested expressions go at least as deep as in the stock `csc`; only the part of the stack that was used takes memory. If a project still kills the worker, the marks of running compilations in `cache/running` tell which one it was. The daemon moves them to `cache/crashed`, starts a new worker and repeats the request, and the stock `csc` compiles that project until its inputs change. When several compilations were running, all of them go to `csc`: the answer is the same, only slower.

The daemon divides the cores of the machine between workers that have requests, and tells each its share through its standard input. A worker with nobody waiting keeps what it uses plus one core, the rest goes to the others. MSBuild gets as many nodes as the worker has cores, or half of them if other projects are running or waiting, and those cores count as busy.

`SFAH_PARALLEL` turns the budget into a fixed number of compilations. Then a project keeps its place until its bodies are finished.

The worker runs with lowered priority (nice 5, below normal on Windows), and so do its MSBuild and `csc`. An editor gets a core as soon as it needs one, and no core is kept idle for it.

## Queue, memory and cancellation

Two parties limit the work. The daemon decides whose request starts: builds get `SFAH_PARALLEL` slots (by default one per core), checks four times as many, because a check spends most of its time waiting for its own projects. While a check runs, builds leave one slot free if they have more than one. The worker decides which projects are compiled, as described above. A place in the worker is held only by a compilation that is running: nothing waits for another project, for the same project in another worktree or for MSBuild while holding one, so the two limits cannot block each other.

The daemon keeps the memory of all workers within the budget (`SFAH_MEMORY_MB`, or a quarter of total RAM capped at half of available RAM and at least 1 GB): it evicts caches, then stops an idle worker, and if that is not enough, admits requests one at a time. MSBuild and the stock `csc` are not part of the budget, and the worker runs them one at a time. `sfah status` and `sfah doctor` do not wait in the queue.

An idle worker does not hold on to memory. After 30 seconds without requests it collects garbage and returns free pages to the system; the caches stay. When the system reports memory pressure, an idle worker drops its caches and half of its roots after 5 seconds. Under critical pressure it exits, and requests run one at a time. Without requests an idle worker exits after 15 minutes and the daemon after 60 minutes. Memory is counted the way the system counts it: footprint on macOS, resident pages on Linux. While there are no requests, the daemon wakes up once every 10 seconds.

`SFAH_HOME` must be a new or empty folder, or one that Software Factory at Home made (it holds the file `sfah-home`). Any other folder is refused, and builds use the stock `csc`: `sfah uninstall` deletes `bin`, `cache`, `logs`, `run` and `tmp` there, and the daemon clears old files from `tmp`.

If the path to `SFAH_HOME` is too long for a socket (104 bytes on macOS, 108 on Linux), the sockets live in `/tmp/sfah-<hash of the path>`, accessible only to the owner. macOS specifics and the check to run on a Mac are in [macos.md](macos.md).

When a client has gone, the daemon frees its slot at once and asks the worker to abort the request. An aborted compilation enters neither the disk cache nor the roots, while projects of the same request that are already finished stay. `sfah stop` ends the workers together with their MSBuild: a check answers that the daemon has been stopped (code 2), and a build in progress continues with the stock `csc`.

After the program is updated, new requests go to the new daemon. The old one finishes what it started and exits. They share the disk cache, but each has its own memory budget during that time.

## Ordinary build

After `sfah link` MSBuild runs `sfah-csc` instead of `csc` in one git repository with all its worktrees. The user-level MSBuild import file is one per user and lists the linked repositories by their common git directory. MSBuild finds that directory itself from `.git` and `commondir`, the way `src/repository.rs` does, so in any other repository no `sfah` process starts. A submodule is a repository of its own; a folder outside git cannot be linked. The compilation happens in the same worker with the same trees, metadata and result cache, but without roots. If the daemon cannot serve the request, the stock `csc` runs.

A build writes files, and without `PathMap` the full path of the worktree is in them: in the names of PDB documents, in the path to the PDB inside the assembly, in the names of file-local types, and through hashes in the MVID, the signature and the reference stamps of dependent projects. So the files of one worktree are never copied to another as they are. With `PathMap` they are, unless the path is still in the files, in the messages or in a source, for example because a generator wrote it: such a result serves only its own worktree. A project whose sources name this worktree, or name a file outside it in `#line`, gets a key of its own too, because only here the compiler maps that path. `worker/src/Relocation` rewrites them into the bytes that the stock `csc` would write in this worktree:

- The request has a second key, with marks in place of the root and of the commit hash that the SDK puts into the version. An assembly of the same solution enters it by content without those differences. If the key is known, the sources are parsed and the generators run, because a generator may do anything with a path. Their files must equal the earlier ones up to the marks. An assembly that holds the path as a constant enters the key as it is: a dependent project may have copied that constant into its own code. Analyzers do not run: their messages are taken from the first build with the paths replaced, as for a check.
- The PDB is written again by the same library, with the same additions in the same order as in Roslyn, because the order decides where a blob lies. In the assembly the names, the debug directory and all addresses after it change, then the MVID, the checksum and the signature are computed again.
- Razor puts the position in the generated code into the identifiers of tags, and that code contains `#line` with full paths. When the lengths of the paths differ, these strings, the columns and the offsets for Edit and Continue are recomputed.
- Before the first use a result is relocated to its own place. If this does not give the same bytes, it is never relocated.

A path in the code itself (`CallerFilePath`, an assembly attribute with the folder of a test project) is replaced when it is a whole string that the relocator can derive from the inputs; the string heap, the blob heap and all references to them are then rebuilt. xunit.v3 names the namespace of a test project's entry point after a hash of the path. That name is replaced too. The heap of names is ordered by the last letters of a name, so a new hash there or in the name of a file-local type moves other names; the heap is rebuilt the way the compiler does it.

A project is compiled as before if the path is anywhere else in the assembly or if an author wrote the path of either worktree or its commit hash in a source file, if a `#line` leads out of the worktree by a relative path, if its generators do not create the same files again, if the PDB order depends on the path, or if anything else cannot be computed exactly; the log of the worker names the reason. A project whose sources are embedded in the PDB and contain `#line` is not cached at all: the compiler also embeds the files named there, and they are not among its arguments.

When several worktrees build the same project at once, the first one compiles and the others wait for its result without holding a place in the worker. If it fails, they all compile. `sfah verify` in a second worktree compares relocated files with the stock `csc` too, and says how many there were.

Roslyn keeps bound method bodies until the end of a compilation if at least one analyzer is attached. The SDK always attaches suppressors, which do not need finished bodies, so patch `0004` does not keep them in that case. What this saves in memory and time when a large project is built, and that the result stays the same, is measured in [profiling/LINKBUILD.md](../profiling/LINKBUILD.md). The patch does not affect `sfah check`: a check attaches suppressors after binding the bodies, and only if there is something to suppress.

## The engines and the store under `dotnet`

`sfah front` creates `~/.sfah/front` with `dotnet` (`dotnet.exe` on Windows) and, on macOS and Linux, `gradle` and `java`. When `~/.sfah/front` stands first in `PATH`, a call to `dotnet` passes through two layers (`src/main.rs`): first `src/dotnet.rs` for `build`, `test` and `restore`, then `publish/src/mod.rs` for `publish`, any `restore` that `dotnet.rs` did not take, and pass-through to the real `dotnet`. `sfah build` and `sfah restore` call the two engines directly.

On Linux (and on macOS when `SFAH_BUILD=on`), `dotnet build` and `dotnet test` inside a git repository run on the build engine (`src/engine.rs`), and `dotnet test` then hands test execution to the real `dotnet test --no-build`. On macOS by default, on Windows, outside a git repository, when `MSBUILDTERMINALLOGGER` is set, or for any flag or project the engine refuses, `dotnet.rs` appends the reason to `~/.sfah/engine/handed-over.tsv` and runs the real `dotnet` with environment variables pointing MSBuild's `csc` task at `sfah-csc` (`UseSharedCompilation=false`). `-p:SfahDisabled=true` or `SFAH_BUILD=off` runs stock `dotnet` without `sfah-csc`. Setting `SFAH_BUILD_LOG=<file>` appends one tab-separated line per `build`, `test` or `restore` (`engine`, `sfah` or `stock` and why).

The build engine keeps a record for each target, folder, set of properties and environment (`worker/src/Engine/`): every file that was read, looked for, listed or written, with the parameters of each task, the compiler commands and the copies. The evaluator and the targets are MSBuild's own. They run in the engine host (`engine/host`, NativeAOT where available), and a shared library preloaded into child processes (`engine/trace`, via `LD_PRELOAD` on Linux and `DYLD_INSERT_LIBRARIES` on macOS) notes every file, directory and network connection they touch.

Files inside the worktree, and files outside it that belong to neither the SDK nor an installed package, are compared by content. Files of the SDK and of packages, and files over 4 MB, are compared by length and time. Variables that differ between sessions, such as `TERM` or the marks agents set, do not count, unless a project file or a task assembly of the build names them (`Variables.cs`). A name that a task computes at run time, or reads through another library, is not noticed.

The next build takes the first path that fits:

1. Nothing in the record changed: answer at once. Outputs that are missing come back from a content-addressed store shared by all worktrees.
2. Only files changed that the compiler reads or a `Copy` task copies: compile those projects, then their dependents if the public surface changed, and repeat the copies (`QuickEdit.cs`).
3. The worktree is new or on a new commit: take the outputs of a built neighbour, replace its path and commit, then proceed as in step 2 (`Neighbour.cs`). Assemblies are relocated as in `sfah link`, without running known SDK generators again (`QuickMove.cs`). An unknown generator is run twice here and once in another path; it may differ only by the path and by random GUIDs. Projects that cannot be moved are compiled after all the others, once.
4. Anything else: run the MSBuild targets.

Each of the first three steps refuses openly whenever a task could hide the worktree path in its output, a started program uses the network or escapes tracing, or a file's reader is unknown; then the targets run for the whole solution.

The restore engine (`src/restore/`) evaluates project dependency graphs, reads NuGet feeds, resolves versions by the NuGet rules of SDKs `10.0.404` and `11.0.100`, and writes `project.assets.json` and the generated MSBuild props and targets (`4` threads). It runs behind `dotnet restore` on Linux (and on macOS with `SFAH_BUILD=on`). Properties that alter restore mechanics (`RestorePackagesConfig`, `RestoreNoCache`, `NuGetInteractive` and similar) or unsupported SDKs are handed over. Verification and benchmark tasks live in [restore/README.md](../restore/README.md); `engine/report.cs` and `restore/report.cs` generate `docs/build-engine.md` and `docs/restore.md` once their measurement tables are committed.

Everything else under `dotnet` reaches `publish/` ([publish/README.md](../publish/README.md), measurements in [publish.md](publish.md)). It caches `dotnet publish -o <folder>` and any `dotnet restore` not handled by the restore engine (including macOS by default and Windows), passing `dotnet run`, `dotnet pack` and all other commands straight to the real `dotnet`. A stored `publish -o` is reused when all worktree files, SDK and package contents, system linker/libraries and relevant environment variables match; equal-length version stamps and `git describe` or `git rev-parse` strings are patched directly into finished binaries after re-checking non-SDK generators (and checking analyzers right after the answer). After a miss, the output folder is copied aside so hashing and storing finish in a low-priority background process. `SFAH_PUBLISH=off` bypasses the store. `sfah keep --from <path>... --to <path> -- <command>...` uses the same store for post-publish packaging steps such as macOS `.app` bundling.

## Tests after an edit

`sfah test` builds what the chosen tests need and runs them. The build has one contract: a project, a configuration and a worktree go in; complete output folders come out, or the errors of the compiler, or a refusal with a reason. `worker/src/Outputs` implements it by repeating a recorded ordinary build: the first `dotnet build` runs with a logger, and from its log the worker knows which compiler, `Copy` task or text of the SDK made each file. After an edit it compiles the changed projects through the same `CompilerHost` as `sfah link` does and repeats the copies. When the record does not explain a file or an input that MSBuild interprets has changed, `dotnet build` runs and is recorded again. Another build engine can take this place without a change in the command.

The command starts a job, a process of its own that outlives the deadline of the command. Patch `0005` lets the compiler write the files before the analyzers finish; the tests start at that moment and are stopped if an analyzer finds an error. The rules of refusal, file times and exit codes are in [test-command.md](test-command.md), the measurements in [test-command-times.md](test-command-times.md).

## Kotlin

A Gradle build with Kotlin gets one more worker for `sfah check`, a Java process that hosts the Kotlin compiler of the project. The daemon starts it on the first check of such a build and treats it like the others: the same memory and core budget (the heap may take five eighths of the memory), the same reaction to memory pressure, the same stop when idle. The archives contain the worker but no JDK. The CLI looks for one in `JAVA_HOME`, `PATH`, the folders of SDKMAN!, mise, asdf and Gradle, and the usual system folders. It takes 25 if it can, otherwise the nearest version from 21 up, and the same one for all agents, so that they share a worker. The JDK a project compiles against is not this one: Gradle names it in the plan.

`sfah check` takes the Gradle build and the C# solution at or below the current folder, or the nearest one above. If there are both, it checks both. Only main sources are compiled, not tests.

The worker asks Gradle how each module is compiled and keeps the answer as a plan. Next to it are the files, folders and environment variables the build scripts read, which Gradle records for its configuration cache. Gradle is asked again when one of them changes, or when a file that is not a Kotlin source appears or disappears: Gradle does not record every listing of files. Of `.git` only its presence counts, because in every worktree it is a file with a different path. When the build itself creates a file whose existence it checks, the worker asks a second time, and if the answer is the same, the plan is valid with and without that file: a new worktree does not have it yet. If something was read that cannot be checked, any change to a file that is not a source is enough to ask again.

For each module the worker keeps states: the compiled classes with the incremental data of the compiler, under a hash of everything that went into them. An edit starts from the nearest state, whichever worktree made it. How that works and where the incremental answer is not trusted is described in [kotlin/README.md](../kotlin/README.md).

Plans and states are written to `~/.sfah` and survive a restart. A state is written to a temporary folder and renamed when complete, and its description holds a checksum of every file; what does not match is deleted, not used. The answer does not wait for the writing: a state that was not finished when the worker stopped is lost, and its module is compiled again. States not used for 14 days go, and so do the oldest ones above 8 GB (`SFAH_LIMITS=kotlin-disk-mb=N`).

When an edit breaks other files, the compiler has the first errors long before all of them. The check returns those with a note that the list may be incomplete. `--limit 0` waits for the full list. Exit code 1 is certain in both cases.

The worker refuses what it cannot check exactly as Gradle would: Java next to Kotlin, KSP and kapt, sources generated from other sources, compiler options that point inside the worktree, Android and Multiplatform. [kotlin/README.md](../kotlin/README.md) lists them with the number of projects each one hits. They are not going to be added here: `sfah gradle` is the answer for them. The CLI runs Gradle in the worktree and says in one line that it was slow and why. Gradle prints warnings only for the files it compiles again; `--no-cache` compiles them all. On Windows and without a JDK 21 or newer Gradle always answers.

## Gradle

On macOS and Linux `sfah gradle` answers like the project's own `./gradlew`. When `~/.sfah/front` is first in `PATH`, `gradle` goes to the same client, and so does `./gradlew` when `JAVA_HOME` is empty: `./gradlew` starts `java -jar .../gradle-wrapper.jar`, which `.sfah/front/java` intercepts (unless Java agent or debugger flags are present or `SFAH_GRADLE=off`) without starting the wrapper JVM; every other `java` command `exec`s the real `java`. The client is the `sfah` binary itself. It reads the wrapper properties next to the project, finds the engine for that Gradle version, and talks over a Unix socket to one Gradle daemon under `~/.sfah/gradle` that serves all worktrees of the user.

The engine is assembled under `~/.sfah/gradle-dists` on first use. Its files come as hard links from the stock distribution that the wrapper (or `PATH`) provides, with three overlay jars from `libexec/sfah/gradle/<version>` placed at the front of the class path. Covered versions are listed in [gradle/engine/patches/gradle/versions.json](../gradle/engine/patches/gradle/versions.json) (8.13 through 9.9.4; releases carry all of them, local builds carry 9.9.4 unless `SFAH_GRADLE_VERSIONS` names more). A version without an overlay, a wrapper with a custom distribution URL, or an option the fast client cannot parse runs stock Gradle (or stock Gradle's launcher against the engine).

On Linux x64 the engine also builds as a single GraalVM native executable embedding Java 25 ([gradle/native/README.md](../gradle/native/README.md), measurements in [native-gradle.md](native-gradle.md)). Plugins and build scripts stay ordinary bytecode and are loaded at run time by GraalVM's two-tier JIT with Metaspace mark-and-sweep class unloading and `RuntimeCodeArena`. Because Gradle supports Java 25 from 9.1 on, 8.13 to 9.0 stay on the JVM; CI (`gradle-native.yml`) builds native images for 9.1.0, 9.2.1, 9.3.1 and 9.9.4. The image is not inside the main release archive: `libexec/sfah/gradle/<version>/native.pin` holds its jar id, image id, SHA-256, size and URL. The first build of that version runs on the JVM and spawns `sfah gradle-native <version>` in the background to download the `.tar.zst` archive (about 300 MB compressed, 781 MB unpacked for 9.9.4) via `curl` into `~/.sfah/gradle-native`. `--offline` and `SFAH_GRADLE_NATIVE=off` skip the download. Builds that ask for a daemon JDK other than 25, a Java agent, or a debugger fall back to the JVM (`jvm.log`).

Four kinds of work are shared across worktrees:

- The configuration cache is taken from another worktree after a proof. The same build is configured in two folders with different names; if the entries are equal after the paths are replaced, the entry is good for any folder. What the build scripts read is part of its key.
- The outputs of a task come from the store when a neighbour ran it with the same inputs. If its inputs name a path of the worktree, they are given out only after two worktrees have made the same bytes. Two kinds of tasks always run, as in stock Gradle: checks (tests, `Exec`, `JavaExec` and verification tasks of plugins), because their result can depend on the clock, the network or undeclared files, and tasks whose author does not promise that the declared inputs are complete.
- A Kotlin, KSP, kapt or Java compile task that has to run starts from the nearest finished compiler state, whichever worktree made it. [gradle/engine/kotlin/README.md](../gradle/engine/kotlin/README.md) lists where such a state is refused.
- A test worker JVM that has already loaded Gradle's test classes waits in advance and runs once when its command, environment and class path match. When tests are selected by `--tests`, classes that provably match no pattern are filtered out before reaching the runner.

Gradle resolves and verifies dependencies itself. An experimental service in the `sfah` daemon (`src/maven/`, `gradle/restore/`, [gradle-restore.md](gradle-restore.md)) replaces the HTTP downloads underneath Gradle's resolver, fetching each file once across worktrees and walking POM chains ahead of Gradle while respecting repository order and content filters. `sfah maven on` connects stock Gradle via an init script in the Gradle user home (`sfah maven off` removes it, `sfah maven status` prints counters), and `SFAH_MAVEN=on` enables it in `sfah gradle`. It is off by default until verified across the full project suite, and does not run on Windows or on Java older than 17.

`gradle/engine/verify.cs` makes random edits across three worktrees and compares outputs, task outcomes and messages with a clean stock Gradle build under the same path. The results and timings are in [gradle-builds.md](gradle-builds.md).

## Proofs and experiments

Four efforts live in the repository alongside the product. The first runs in CI; the other three are prototypes and do not ship in release archives:

- Verus proofs in [verified/](../verified/README.md). `mise run verified` (run on every push on Linux x64) checks machine-verified Rust theorems for build-step reuse after arbitrary edit sequences, taking outputs over into a new worktree, replacing folder and commit strings in text outputs, concurrent answer-cache reads and writes, and checkers for register allocation and integer IL-to-x64 translation. Every `assume` or `external_body` must be listed in `verified/assumptions.tsv`, and planted mutants in `mutants.tsv` must fail verification. Because the shipping build engine is C#, `verified/reuse/against` runs differential random tests comparing `QuickEdit.cs`, `Neighbour.cs` and `Relocation.cs` with the proven Rust models and checking that planted faults are caught.
- Incremental and separate-object NativeAOT in [ilc/](../ilc/README.md). Two prototypes tackle `dotnet publish` times with NativeAOT. First, `ILC_WARM=1` keeps whole-program ILC resident on Linux x64 and recompiles only changed and inlining-affected method bodies, cutting ILC time after a method-body edit from 16 s to 2.3 s on an ASP.NET Core minimal API and from 59 s to 12 s on SourceGit while producing byte-identical object files; edits that add types, methods or reachable edges fall back to a clean build ([incremental-ilc.md](incremental-ilc.md)). Second, [ilc/objects/](../ilc/objects/README.md) and [ilc/mac/](../ilc/mac/README.md) compile one cached object file per assembly (splitting assemblies above 256 KB) and patch a pre-linked base binary for development builds on Linux x64 and macOS arm64, reaching 1.6 s for ILC and link after a method-body edit on a 135-project app on an Apple M4 Pro limited to 4 cores ([ilc/mac-report.md](../ilc/mac-report.md)).
- Direct IL-to-ELF compiler in [direct/](../direct/README.md). Compiles IL directly into a finished Linux x64 `glibc` executable without RyuJIT, object files or `clang`/system linker (`compiler/Jit`, `compiler/Graph`, `compiler/Link`), with an optional resident daemon (`SFAH_DIRECT_RESIDENT=1`) for method-body edits across non-package assemblies and deterministic per-method JSON traces (`SFAH_DIRECT_TRACE`) verified by standalone register-allocation and GC-liveness checkers (`direct/tests/trace/`).
- Shared Rust compilation across Cargo worktrees in [rust/](../rust/README.md). `sfah-rust` (Linux only, tested with `rustc` 1.101.0) wraps `cargo check`, `build` and `test`, seeds new worktrees from `~/.cache/sfah-rust-store`, and skips crates whose inputs and dependency interface hashes (written by a patched `rustc_metadata` that strips source spans and non-`const` function bodies) have not changed.

## Known limits

- Supported `.NET` SDKs are `10.0.404` and `11.0.100` only. Under SDK `11.0.100`, a project targeting `net10.0` references the `net10.0` targeting pack's analyzers and generators, which `sfah-worker-native` treats as another version and compiles in the `.NET` runtime helper.
- Intel Macs have no release archive. Windows has no build, restore or Gradle engine and no standalone Kotlin check, and Windows CI jobs run with `continue-on-error` on nightly builds.
- On macOS, the build and restore engines are off unless `SFAH_BUILD=on`; system binaries protected by SIP (`/bin/sh`, `/usr/bin/git`) strip `DYLD_INSERT_LIBRARIES`, so builds whose targets invoke them cannot skip target execution ([macos.md](macos.md)). File change checks use `ctime` on Linux, but still rely on write time (`mtime`) on macOS and Windows.
- Changing a declaration reruns all analyzers of that project, and changing an API in a base project of a large solution still costs tens of seconds (`51 s` on OrchardCore, 260 projects, [first-check.md](first-check.md)). In `publish/`, any source edit or any `git describe` length change (such as the first commit after a tag) runs a full stock publish ([publish.md](publish.md)).
- Native Gradle is built only for Linux x64 and Java 25 (Gradle 9.1.0, 9.2.1, 9.3.1, 9.9.4); 8.13 to 9.0 stay on the JVM. In [gradle-builds.md](gradle-builds.md), 18 of 30 full-hit cases (mostly cold daemon starts and a single large Kotlin module) still exceed the 5 s target. Android builds have not been tested because the Android SDK asks for a licence.
- No performance guarantee in [guarantees.md](guarantees.md) is promised yet, so releases are built with `--unguaranteed` (`NOT-GUARANTEED.txt`). A few stage lines in `sfah check -v` and fallback reasons in `sfah status` still come from the C# worker in Russian.
