# AGENTS.md

Software Factory at Home is a compiler daemon that lets many coding agents, each in its own git worktree, share compilation work. C# works. Gradle projects get a drop-in, faster Gradle (`gradle/`); the type check of Kotlin/JVM without it works and is not extended (`kotlin/README.md`). `README.md` is for the people who add the skill to their agents: no commands of `sfah` and no build instructions there. `BLUEPRINT.md` is the contract: read it before you change behaviour.

## The goal of the project

Fix software development with agents outside JavaScript, for all major languages.

JavaScript became sane for agents only after most of its tools had been replaced:

- JavaScript by TypeScript
- webpack by Vite and Rspack
- Babel by compilers written in Go and Rust
- `tsc` by `tsgo` and `tsrs`
- Node.js by Bun
- many similar tools in the same way

Other languages still have the old tools: slow, one process per worktree, built for one developer with one copy of the project. Each of them needs the same work. C# comes first, Kotlin second; NativeAOT and `rustc` are being worked on.

What this means for decisions:

- The compiler is only one part. The build system, package restore, code generators, the linker and the test runner make an agent wait too, and all of them are in scope. If patching a tool is not enough, replace it, as uv replaced Poetry. MSBuild is the first case, Gradle the second.
- An agent wants to run tests. Change, build and a small number of tests must fit in the lifetime of the model's prompt cache, 5 minutes, for a project of any size and any number of worktrees. A package restore must not take longer than 5 seconds on 4 CPUs, 16 GB and a normal internet connection, as with uv and Bun, in huge projects too. A type check without a build is the light mode for questions about types.
- Any build action that does not involve LLVM takes at most 5 minutes on 4 threads and 16 GB, for a humongous project too, also the first one with an empty cache. That is the lifetime of the model's prompt cache; plan for 4 minutes. NativeAOT has its own code generator, so it is included. The LLVM back end of `rustc` and Kotlin/Native are not, but the work around them is. Downloads and the run time of a whole test suite are counted apart.
- A full cache hit takes at most 5 seconds in every build pipeline we handle: build, tests, publish, packaging, for MSBuild, NativeAOT, Gradle, Android, Cargo and whatever comes next, for a project of any size. A full hit means that neither code nor dependencies changed since a build on this machine, also when the outputs were deleted or the build ran in another worktree or on another branch. The time is that of the whole command, from its start until the result is in place, and the result is the one that a clean build with the same options gives.
- Replacement is drop-in for 99% of workflows. An agent keeps calling `dotnet build`, `dotnet test`, `./gradlew` and the rest; the project says once how to substitute our tools under those commands. Where the substitution can be done cleanly (mise, Nix, devenv and other ways that own `PATH`), an agent keeps the usual command; making it call `sfah` there is a non-goal. Where there is no clean way, for example with a system-wide `dotnet`, the skill tells the agent to use `sfah`.
- The substitution is offered through every common way of pinning an SDK version: mise, Nix, `global.json`, SDKMAN!, asdf, the Gradle wrapper and the like. A project turns it on in the file that already pins its toolchain.
- Replace the tool, not the project. Source code, project files, packages and plugins keep working and give the same result. A replacement has to be complete: every case that still needs the original tool is a defect to fix, not a feature. Until it is fixed, refuse or hand over openly, count it, and never return a wrong result.
- For Gradle the goal is a drop-in, blazingly fast replacement for existing projects: the same commands, build scripts, wrapper and plugins, the same results. Building Kotlin without Gradle is a non-goal: everything around the compiler (KSP, compiler plugins, Android, Multiplatform) would have to be written a second time. Work of the Kotlin compiler is reused between worktrees inside Gradle's own compile tasks.
- Any typical project has to become fast without changes to it. The only time we do not answer for is spent in bad code of the user or of a plugin, for example slow work in a Gradle build script. Prove that with a profile and name the plugin or script and the seconds. Code that is slow because the tool runs it cold or repeats it is our problem.
- Every compiler and build tool that we ship is compiled ahead of time to native code: Roslyn and the build engine with NativeAOT, Gradle and the Kotlin compiler with GraalVM native image. No JIT warm-up, no runtime to start, little memory. This comes first and optimisation second: a tool moves to native code, and only then do we make it faster. Code of others, such as source generators, analyzers, MSBuild tasks, Gradle plugins and compiler plugins, arrives as bytecode and has to keep working. It runs outside the native compiler, in a helper process or an interpreter, or is itself compiled ahead of time and cached. Our own ahead-of-time compilation, of what we ship and of users' NativeAOT programs, must cross-compile: a Mac builder has to be able to build for every target we support (macOS, Linux and Windows, x64 and arm64), except where the program's own foreign code cannot be built there. Today `sfah` itself meets this, and on every platform except Intel Macs the C# worker and the build engine (`docs/architecture.md`, "Native code"); each tool that still needs a JIT is a defect to fix.
- A test that was not run must never look like a test that passed. This holds for every language and every tool. The old success of a test may be shown again only if everything the test used is known to be the same: its code and all code it can reach, its arguments, and what it touched while it ran, which means every file it read, folder it listed, environment variable it asked for and program it started. These are noted while the test runs; inputs that a build file declares are not enough, because nobody declares them completely. A test that used the network, the clock, randomness or anything we cannot note always runs. If we do not know, it runs. A failure is never kept. The output says how many tests were not run and why, and one option runs all. Zed's Corgi keys a success by the test program alone, and Gradle by declared inputs: do not repeat that. Where the original tool itself skips a test (Gradle in the same worktree), we may do the same and never more.
- Reuse of test results has to work for a few selected tests, because that is what agents run. A cache that only knows complete test runs is useless here.
- The daemon, the shared cache and the memory budget are common to all languages. Do not build them again for each one.

## Isolation: the other reason people go to the cloud

Speed and memory are not the only reasons to rent a cloud software factory. An important one is to keep your own computer safe from what agents do on it.

The local answer exists: a well restricted container per agent, with Docker or Apple's `container`. It is too heavy today, because every container needs its own build system, compiler server and caches, and that is gigabytes for each agent. If a container holds only the agent and a very light compiler, a laptop can run many of them. So light tools do not only save memory: they make isolation at home affordable.

This is a direction. It is neither built nor measured yet, and one question is open. Our savings come from one daemon that all worktrees share, and a build runs code of the project: MSBuild tasks, generators, analyzers, Gradle plugins, tests. A daemon outside the containers must not run that code for them, or an agent gets out of its container through its own build, and one agent must not be able to put a wrong result into the cache of another. Keep this in mind when you decide what runs in the daemon and what runs beside the agent.

## Layout

- `src/`: the Rust program `sfah`. It is the CLI, the stand-in for `csc` and the daemon.
- `worker/`: the C# worker that hosts our Roslyn, one process per SDK version.
- `engine/`: the build engine around that worker: `host/` runs MSBuild's evaluator and targets in a process that stays, `weave/` and `native/` make it a NativeAOT program, `trace/` is the library that notes which files a build touches. `proof.cs` compares the engine with stock builds, `study.cs` measures it, `report.cs` writes `docs/build-engine.md` from `data/`. The records and the fast paths are in `worker/src/Engine/`, the client in `src/engine.rs`.
- `verified/`: statements about reuse and about the direct compiler with proofs in Verus, and the comparison of the proven engine with the running one. `mise run verified` checks all; read `verified/README.md` before you change `QuickEdit.cs` or what a record or a cache key holds.
- `src/restore/`: the package restore engine. `restore/` compares it with NuGet and measures it against uv and Bun.
- `gradle/`: the drop-in Gradle. `engine/` has the patches and classes added to a stock Gradle, one patch per line of versions (`patches/gradle/versions.json`), the comparison with stock Gradle and the measurements; `engine/kotlin/` the reuse of Kotlin, KSP and kapt work. `restore/` is the fast download of dependencies: the hook inside Gradle; its server is `src/maven/`. `native/` is Gradle as a native image: it does not ship yet and is to become the product. The client is `src/gradle/`: it starts without a JVM and puts an engine together from the Gradle that the wrapper has downloaded.
- `direct/`: an experiment that does not ship: a compiler from IL to a finished Linux executable, without RyuJIT and a linker. `direct/README.md` describes it.
- `rust/`: a prototype that does not ship: stock `cargo` with our program in place of `rustc`, so that worktrees share compiled crates and a crate is skipped when the interfaces under it are the same. `rust/README.md` describes it.
- `kotlin/worker/`: the Java worker that hosts the Kotlin compiler. The rest of `kotlin/` measures it and compares it with Gradle.
- `roslyn/`: patches for Roslyn and the supported SDK versions. The patched sources live in the ignored `.roslyn/`: a change there is lost unless it becomes a patch.
- `skills/`: the skill that users install for their agents.
- `tests/`: Rust tests, including end-to-end runs on real SDKs. `fuzz/` compares random edits with a full check, `compat/` compares our Roslyn with the stock one.
- `bench/`, `profiling/`, `reuse/`: measurements and their data.
- `packaging/`: archives, installer, Homebrew formula, and the dotnet substitution for mise (`mise/`) and Nix (`nix/`) with their clean-HOME checks (`mise run packaging:mise`, `mise run packaging:nix`). The checks use `packaging/sample`.
- `src/dotnet.rs`: the program under the name `dotnet` serves `build`, `test` and `restore` with the engines on Linux (on macOS with `SFAH_BUILD=on`), and with the csc substitute elsewhere or when an engine refuses; the rest goes to `publish/`'s stand-in or the real `dotnet`.
- `docs/`: start with `docs/architecture.md`, then `docs/reuse.md`. `docs/build-engine.md` and `docs/restore.md` say what the engines do and how fast.

## Commands

Tools and tasks go through mise. Without mise installed, use `scripts/mise` (`scripts\mise.cmd` on Windows).

```
mise install          # Rust and both .NET SDKs, pinned
mise run build        # sfah and the workers, into artifacts/dist
mise run test         # build, clippy, all tests
mise run lint:ci      # GitHub Actions workflows
mise run gradle:build # the patched Gradle for development; gradle:test, gradle:verify and gradle:measure use it
mise tasks            # everything else
```

For a change in Rust only, `cargo fmt --check` and `cargo clippy --all-targets -- -D warnings` answer fastest. Run `mise run test` before you call a change to `src`, `worker` or `roslyn` done.

In a fresh clone run `scripts/mise trust` first. `scripts/mise` downloads a pinned mise and checks its SHA-256, so only git has to be installed. On Windows, Rust also needs the linker from Visual Studio Build Tools (the C++ workload).

The program ends up in `artifacts/dist/bin`, its workers in `artifacts/dist/libexec`: keep them together. To try a build with an agent, put `artifacts/dist/bin` in PATH and add the skill from the checkout, `bunx skills add <checkout>`: the agent finds the program and installs nothing.

The first build compiles Roslyn and needs a lot of memory. It also downloads the stock archive of the main Gradle version. A release contains all supported versions; a build for yourself contains the main one, or those you name in `SFAH_GRADLE_VERSIONS=8.14.3,9.6.1` (`all` for every one). Run one heavy build, test or measurement at a time.

## Rules

- Optimise only what a profile shows. Before changing code for speed or memory, profile the case and record where the time or memory goes; aim the change at the largest costs, and profile again to show what it gained. A change that no profile justifies, or that does not show its gain, is not kept.
- A wrong "clean" answer is the worst bug this project can have. When reuse is in doubt, check again in full. A bug in reuse gets a test that fails without the fix.
- If the daemon cannot compile, `dotnet build` must still work through the stock `csc`. A Gradle version without an engine runs as the project's own Gradle, and the command says so.
- Only agents use the CLI, and to build or test only where the usual command cannot be substituted cleanly. A person adds the skill, for all projects or for one, and never has to run `sfah`. Design commands, output and errors for an agent, and describe installation and setup in the skill.
- New scripts are C# file-based apps (`dotnet run --file x.cs`), not Python or shell. The exception is `packaging/install.sh`.
- Code comments are in Russian. CLI messages, help and the messages of the installer are in English, like documents, reports and this file.
- In prose the product is "Software Factory at Home". `sfah` is only the command.
- Write short and plain, without marketing language.
- Finish the code before you measure it.
- A failed check says in its own log why it failed. A comparison prints what differs: the names, the first lines of the difference between ours and stock, and the command that repeats that one case. A count such as "differences 9" is not a diagnosis, and a file saved aside does not replace the log: agents often cannot download it. A check that cannot do this is fixed first, before anyone looks for the bug.
- Do not debug by guessing. Read the evidence of the failure before you name a cause or start a fix. If there is none, say so, and get it: improve the output or repeat the smallest failing case.

## Numbers

Every measured number in a document comes from committed data. The data file has a passport next to it (`<data>.run.json`) with the machine, the commit and the command. Say which numbers are measured and which are calculated.

`docs/ROI.md` and `docs/memory-areas.html` are generated. Do not edit them by hand:

```
mise run bench:roi    # docs/ROI.md, from bench/roi.template.md and bench/results
mise run report       # docs/memory-areas.html, from profiling/
```

Both take `-- --check` to compare the document with its data.

Performance promises are in `perf/guarantees.toml`, and `docs/guarantees.md` says which of them hold (`mise run perf:report`). A promise holds only when `mise run perf` passes on three baseline computers, separately, with data for the code being released; `mise run release` checks this and refuses otherwise (`--unguaranteed` builds a marked release). `perf/README.md` describes the method and how a new pipeline gets its guarantee.
