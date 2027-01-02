```yaml
surfaceId: software_factory_at_home
components:
  - id: compilers
    component: ChoicePicker
    label: "Adapted compilers"
    variant: multipleSelection
    options:
      - {label: "Roslyn for C# — the first compiler, and .NET has no light check of its own", value: roslyn}
      - {label: "Kotlin for JVM projects — a new worktree costs a whole module in Gradle today", value: kotlin}
      - {label: "rustc — add it if the study shows a gain over its own incremental mode", value: rustc}
    value: {"@path": /compilers}
  - id: daemon_topology
    component: ChoicePicker
    label: "Processes"
    options:
      - {label: "Supervisor daemon with a worker per compiler version — one interface for all languages and isolated failures", value: supervisor}
      - {label: "One .NET process with Roslyn inside — the least code while there is a single compiler", value: one_process}
      - {label: "A separate server per compiler without a common daemon — languages evolve independently", value: separate_servers}
    value: {"@path": /daemon_topology}
  - id: core_language
    component: ChoicePicker
    label: "Language of the CLI and the daemon"
    options:
      - {label: "Rust, one binary for the CLI and the daemon — instant start and little memory when idle", value: rust}
      - {label: "C# with NativeAOT — one language shared with the Roslyn worker", value: csharp}
      - {label: "Go — the simplest way to write a process supervisor", value: go}
    value: {"@path": /core_language}
  - id: entry_points
    component: ChoicePicker
    label: "Ways into the daemon"
    variant: multipleSelection
    options:
      - {label: "sfah test — builds what the chosen tests need and runs them, without MSBuild where possible", value: test}
      - {label: "sfah check — type check without code generation, for when the agent only asks about types", value: check}
      - {label: "The stand-in for dotnet — agents keep calling dotnet build, test and restore, and our engines do the work", value: front}
      - {label: "Replacing csc in the ordinary build — dotnet build and tests use the same daemon", value: csc}
      - {label: "sfah verify — comparison with the stock compiler, the basis of trust", value: verify}
      - {label: "MCP server — add it if agents without a terminal become a noticeable share", value: mcp}
    value: {"@path": /entry_points}
  - id: roslyn_integration
    component: ChoicePicker
    label: "How we change Roslyn"
    options:
      - {label: "Own Roslyn builds with targeted patches on top of release tags — they can share between worktrees what the public API cannot", value: own_build}
      - {label: "Stock assemblies from the SDK through the public API — identical to csc and no cost of backports", value: stock_api}
      - {label: "Contributing to upstream Roslyn — no patches to maintain if they are accepted", value: upstream}
      - {label: "Extending VBCSCompiler — an existing compile server and MSBuild protocol", value: vbcscompiler}
    value: {"@path": /roslyn_integration}
  - id: project_inputs
    component: ChoicePicker
    label: "Where compilation arguments come from"
    options:
      - {label: "MSBuild design-time build — exact csc arguments without compiling", value: design_time}
      - {label: "Binlog of the last full build — needs no separate MSBuild pass", value: binlog}
      - {label: "MSBuildWorkspace — a ready model of the solution and its projects", value: msbuild_workspace}
    value: {"@path": /project_inputs}
  - id: build_substitution
    component: ChoicePicker
    label: "How builds reach the daemon"
    variant: multipleSelection
    options:
      - {label: "The stand-in for dotnet, first in PATH where the project pins its SDK — takes the whole command, not only the compiler", value: front}
      - {label: "User-level MSBuild import that sets the path to csc — a standard mechanism; the import itself checks which repository the project belongs to", value: user_import}
      - {label: "Directory.Build.props in the repository — the setting is visible to the whole team and CI", value: repository_props}
      - {label: "Replacing csc.dll inside the SDK — also catches builds that ignore MSBuild properties", value: replace_csc}
    value: {"@path": /build_substitution}
  - id: check_scope
    component: ChoicePicker
    label: "What a check covers"
    variant: multipleSelection
    options:
      - {label: "Diagnostics of declarations and method bodies — these are the type errors", value: diagnostics}
      - {label: "Source generators — without them generated types cause false errors", value: generators}
      - {label: "Project settings: nullable, NoWarn, warnings as errors — the same verdict as the build", value: settings}
      - {label: "Analyzers — enable them if agents regularly fail on them in CI", value: analyzers}
    value: {"@path": /check_scope}
  - id: cache_key
    component: ChoicePicker
    label: "Cache key"
    options:
      - {label: "Content hash and relative path — identical between worktrees", value: content}
      - {label: "Absolute path, size and modification time — cheaper to compute, fine for a single worktree", value: timestamp}
      - {label: "Git object ids — free for unchanged tracked files", value: git}
    value: {"@path": /cache_key}
  - id: shared_cache
    component: ChoicePicker
    label: "What worktrees share"
    variant: multipleSelection
    options:
      - {label: "Metadata of referenced assemblies — the framework and NuGet are the same in all worktrees", value: metadata}
      - {label: "Syntax trees — a shared root and a diff per worktree", value: syntax}
      - {label: "Symbols and binding of unchanged code — the main memory cost, reachable only through patches", value: symbols}
      - {label: "Results of a whole compilation — an untouched project in a new worktree is free", value: results}
      - {label: "Everything that a change of project settings does not affect — language version, dependencies and options change in one worktree, the rest stays shared", value: settings}
      - {label: "Generator outputs on their own — add them if generators take a noticeable share of check time", value: generators}
    value: {"@path": /shared_cache}
  - id: cached_failure_policy
    component: ChoicePicker
    label: "Errors found with the cache"
    options:
      - {label: "A red result from the cache is checked again without the cache — the agent gets no false errors", value: recheck}
      - {label: "All results are returned at once — minimal latency", value: return}
      - {label: "Projects with generators do not cache results — correctness is easier to reason about", value: no_generators}
    value: {"@path": /cached_failure_policy}
  - id: skill_scope
    component: ChoicePicker
    label: "Where the skill is added"
    options:
      - {label: "The person chooses: all projects or one — a trial in one project does not touch the others", value: choice}
      - {label: "Always for all projects — one step and nothing to choose", value: global}
      - {label: "Always in the repository — the whole team gets it with the code", value: repository}
    value: {"@path": /skill_scope}
  - id: dotnet_versions
    component: ChoicePicker
    label: ".NET versions"
    variant: multipleSelection
    options:
      - {label: ".NET 10 — the current LTS", value: net10}
      - {label: ".NET 11 — the latest release", value: net11}
      - {label: ".NET 8 — add it if target users stay on it after its end of support", value: net8}
    value: {"@path": /dotnet_versions}
  - id: platforms
    component: ChoicePicker
    label: "Platforms"
    variant: multipleSelection
    options:
      - {label: "macOS arm64 — the laptop all this is for", value: macos}
      - {label: "Linux x64 and arm64 — CI and remote machines", value: linux}
      - {label: "Windows — the main .NET audience on desktops", value: windows}
    value: {"@path": /platforms}
dataModel:
  compilers: [roslyn, kotlin]
  daemon_topology: [supervisor]
  core_language: [rust]
  entry_points: [test, check, front, csc, verify]
  roslyn_integration: [own_build]
  project_inputs: [design_time]
  build_substitution: [front, user_import]
  check_scope: [diagnostics, generators, settings]
  cache_key: [content]
  shared_cache: [metadata, syntax, symbols, results, settings]
  cached_failure_policy: [recheck]
  skill_scope: [choice]
  dotnet_versions: [net10, net11]
  platforms: [macos, linux, windows]
```

# Software Factory at Home: compile daemon, CLI and Roslyn

## Goal

One compile daemon for the whole machine and the `sfah` CLI, through which agents and builds talk to it. The user keeps many agents in git worktrees of one repository on a laptop. What an agent wants is to run tests. So the main goal: change, build and a small number of tests fit in the lifetime of the language model's prompt cache, for a project of any size and any number of worktrees. The common lifetime is 5 minutes, and we plan for an answer within 4. Memory must barely grow with the number of worktrees.

The product closes two gaps. C# has no counterpart to `tsc --noEmit`: `sfah check` provides it for the moments when an agent only asks about types. Existing reuse knows nothing about worktrees: MSBuild skips a project only if nothing in it has changed, and every worktree pays for everything again. A cache shared between worktrees is needed from the second agent on.

The CLI is designed only for agents. A person does one thing: adds the skill, for all their projects or for a single one. Everything else, from installing the program to removing it, the agent does by following the skill.

## Compilers

Each compiler is a worker behind the same daemon and the same `sfah check`. Roslyn comes first, Kotlin second.

<!-- A2UI object ref compilers

Adapted compilers: any of
Roslyn for C# — the first compiler, and .NET has no light check of its own,
Kotlin for JVM projects — a new worktree costs a whole module in Gradle today,
rustc — add it if the study shows a gain over its own incremental mode
Chosen: Roslyn for C# — the first compiler, and .NET has no light check of its own, Kotlin for JVM projects — a new worktree costs a whole module in Gradle today
-->

Gradle projects get a drop-in replacement for Gradle: the same commands, build scripts and plugins, the same results, much faster. Building Kotlin without Gradle is not a goal. Inside Gradle's own compile tasks the Kotlin compiler starts from the nearest state another worktree has left, so compiler plugins, annotation processors, Java in the same module, Android and Multiplatform keep working the way the project set them up. The type check of plain Kotlin/JVM modules without Gradle stays as a light mode and is not extended.

### Gradle

The engine is the project's own Gradle version with our classes in front of its class path. It is put together on the user's machine from the distribution that the project's wrapper has downloaded, so the program ships only the patches, about 1 MB per version. One process serves all worktrees. A worktree takes from its neighbours the configuration, the outputs of tasks and the nearest state for incremental compilers. It never takes the result of a test or another check: those run where stock Gradle would run them. Dependencies are fetched by the common daemon, many at a time, into one store for the machine.

A configuration or an output that Gradle itself would not share is shared only after a proof: two runs in folders with different names have to give equal bytes, and everything they read is part of the key. Whatever cannot be proven runs as in stock Gradle.

`./gradlew` and `gradle` reach the engine through a `java` and a `gradle` that stand first in `PATH`, or as `sfah gradle` where `JAVA_HOME` or a system-wide tool gets in the way. A version without a patch runs as the project's own Gradle, and the command says so.

## System shape

```mermaid
flowchart LR
    agent["Agent: sfah test, sfah check"] --> daemon
    front["dotnet build, test, restore"] --> daemon
    msbuild["Stock MSBuild: Csc task"] --> shim["sfah csc"] --> daemon
    daemon["Daemon: routing, queue, memory budget"]
    daemon --> w10["Roslyn worker, SDK 10"]
    daemon --> w11["Roslyn worker, SDK 11"]
    w10 --> host["Engine host: MSBuild's evaluator and targets"]
    w10 --> c10[("Shared worker cache")]
    w11 --> c11[("Shared worker cache")]
```

The daemon owns process lifetimes and the common memory budget. A worker owns the compiler and the object cache. Everything that knows about C# lives in the worker.

## Daemon and CLI

A worker is a separate process per compiler version. Versions do not mix in one process, and a crash of an analyzer or generator does not bring the daemon down.

<!-- A2UI object ref daemon_topology

Processes: choice between
Supervisor daemon with a worker per compiler version — one interface for all languages and isolated failures,
One .NET process with Roslyn inside — the least code while there is a single compiler,
A separate server per compiler without a common daemon — languages evolve independently
Chosen: Supervisor daemon with a worker per compiler version — one interface for all languages and isolated failures
-->

The CLI runs on every edit and every compilation, so it starts instantly. The daemon starts by itself on first use. The CLI, the daemon and the workers talk over a Unix socket on macOS and Linux and over a named pipe on Windows.

<!-- A2UI object ref core_language

Language of the CLI and the daemon: choice between
Rust, one binary for the CLI and the daemon — instant start and little memory when idle,
C# with NativeAOT — one language shared with the Roslyn worker,
Go — the simplest way to write a process supervisor
Chosen: Rust, one binary for the CLI and the daemon — instant start and little memory when idle
-->

<!-- A2UI object ref entry_points

Ways into the daemon: any of
sfah test — builds what the chosen tests need and runs them, without MSBuild where possible,
sfah check — type check without code generation, for when the agent only asks about types,
The stand-in for dotnet — agents keep calling dotnet build, test and restore, and our engines do the work,
Replacing csc in the ordinary build — dotnet build and tests use the same daemon,
sfah verify — comparison with the stock compiler, the basis of trust,
MCP server — add it if agents without a terminal become a noticeable share
Chosen: sfah test — builds what the chosen tests need and runs them, without MSBuild where possible, sfah check — type check without code generation, for when the agent only asks about types, The stand-in for dotnet — agents keep calling dotnet build, test and restore, and our engines do the work, Replacing csc in the ordinary build — dotnet build and tests use the same daemon, sfah verify — comparison with the stock compiler, the basis of trust
-->

## Roslyn

Software Factory at Home ships its own build of Roslyn: a release tag and a small set of patches. The patches change how compilation data is stored and reused. The code of checks, lowerings and passes stays stock and the public API does not change, so analyzers and generators load unmodified. To every consumer a tree behaves as before, while inside it holds a reference to the shared root and the worktree's diff.

<!-- A2UI object ref roslyn_integration

How we change Roslyn: choice between
Own Roslyn builds with targeted patches on top of release tags — they can share between worktrees what the public API cannot,
Stock assemblies from the SDK through the public API — identical to csc and no cost of backports,
Contributing to upstream Roslyn — no patches to maintain if they are accepted,
Extending VBCSCompiler — an existing compile server and MSBuild protocol
Chosen: Own Roslyn builds with targeted patches on top of release tags — they can share between worktrees what the public API cannot
-->

The price of this choice is carrying the patches over to every new SDK release. The set stays small, and only latest and LTS are supported. A worker serves a project when its build matches the Roslyn version in the project's SDK; in all other cases the stock `csc` runs.

> [!IMPORTANT]
> Roslyn syntax trees are already immutable and share nodes. The memory per worktree copy goes mostly into symbols and binding, and source symbols are tied to their compilation.

For a check, compilation arguments come from MSBuild itself: `sfah check` runs a design-time build once, remembers the `csc` command line and asks again only after project files or the set of sources change.

<!-- A2UI object ref project_inputs

Where compilation arguments come from: choice between
MSBuild design-time build — exact csc arguments without compiling,
Binlog of the last full build — needs no separate MSBuild pass,
MSBuildWorkspace — a ready model of the solution and its projects
Chosen: MSBuild design-time build — exact csc arguments without compiling
-->

## Building and restoring

The goal is that no command an agent types starts stock MSBuild or NuGet. Under the name `dotnet`, `sfah` serves `build`, `test` and `restore` with its own engines and gives the output, the exit code and the files of the stock command.

The build engine keeps MSBuild's own evaluator and targets, because project files, packages and their tasks must keep working. They run in a process that stays in memory, and only when they have to. During such a build the engine records every file that was read, looked for, listed or written. The next build does only what a change needs: nothing, a compilation and its copies, or taking over the outputs of another worktree. When the record does not say what a change affects, the targets run. When the engine itself refuses, stock `dotnet build` runs, and the reason is written down.

Tests that did not run never look like tests that passed. A command or task that runs tests during the build runs again whenever stock would run it, and so does a command that leaves no files, uses the network, asks for the time, or names a variable that every session has its own. A target that stock considers fresh stays silent, as with stock, but its result is never carried to another worktree or taken from an earlier build. Programs that ask for the time only while they start, such as Node, are trusted after two builds wrote the same files, and only until the end of the day. `sfah test` hands over the unseen answer of an earlier run only if the sources and the environment are the same, and says when that run ended.

The restore engine reads feeds, resolves the graph and writes the same files as `dotnet restore`. What it does not know goes to stock.

A result counts only if it equals a clean stock build at the same path. The proof (`mise run engine:proof`, `mise run restore:measure`) compares real repositories, random edits in two worktrees, and plants bugs that it has to find. Both engines serve Linux and macOS. On Windows they wait for the proof to pass there, and until then the stand-in replaces only the compiler.

`sfah link` connects one git repository with all its worktrees. The import that installs the replacement lives at user level, so repositories stay unchanged, and it applies only to projects of the connected repositories.

<!-- A2UI object ref build_substitution

How builds reach the daemon: any of
The stand-in for dotnet, first in PATH where the project pins its SDK — takes the whole command, not only the compiler,
User-level MSBuild import that sets the path to csc — a standard mechanism; the import itself checks which repository the project belongs to,
Directory.Build.props in the repository — the setting is visible to the whole team and CI,
Replacing csc.dll inside the SDK — also catches builds that ignore MSBuild properties
Chosen: The stand-in for dotnet, first in PATH where the project pins its SDK — takes the whole command, not only the compiler, User-level MSBuild import that sets the path to csc — a standard mechanism; the import itself checks which repository the project belongs to
-->

<!-- A2UI object ref check_scope

What a check covers: any of
Diagnostics of declarations and method bodies — these are the type errors,
Source generators — without them generated types cause false errors,
Project settings: nullable, NoWarn, warnings as errors — the same verdict as the build,
Analyzers — enable them if agents regularly fail on them in CI
Chosen: Diagnostics of declarations and method bodies — these are the type errors, Source generators — without them generated types cause false errors, Project settings: nullable, NoWarn, warnings as errors — the same verdict as the build
-->

## Shared cache

The cache is content-addressed, and paths are normalised relative to the worktree root. Separators and the case of paths follow the rules of the file system, so the key works the same way on all platforms. The same file in thirty worktrees is one entry. A project with the same inputs is compiled once.

<!-- A2UI object ref cache_key

Cache key: choice between
Content hash and relative path — identical between worktrees,
Absolute path, size and modification time — cheaper to compute, fine for a single worktree,
Git object ids — free for unchanged tracked files
Chosen: Content hash and relative path — identical between worktrees
-->

<!-- A2UI object ref shared_cache

What worktrees share: any of
Metadata of referenced assemblies — the framework and NuGet are the same in all worktrees,
Syntax trees — a shared root and a diff per worktree,
Symbols and binding of unchanged code — the main memory cost, reachable only through patches,
Results of a whole compilation — an untouched project in a new worktree is free,
Everything that a change of project settings does not affect — language version, dependencies and options change in one worktree, the rest stays shared,
Generator outputs on their own — add them if generators take a noticeable share of check time
Chosen: Metadata of referenced assemblies — the framework and NuGet are the same in all worktrees, Syntax trees — a shared root and a diff per worktree, Symbols and binding of unchanged code — the main memory cost, reachable only through patches, Results of a whole compilation — an untouched project in a new worktree is free, Everything that a change of project settings does not affect — language version, dependencies and options change in one worktree, the rest stays shared
-->

A generator can read files and the environment beyond its declared inputs, and then a cached result goes stale. A false error is the most dangerous outcome: the agent starts repairing correct code.

<!-- A2UI object ref cached_failure_policy

Errors found with the cache: choice between
A red result from the cache is checked again without the cache — the agent gets no false errors,
All results are returned at once — minimal latency,
Projects with generators do not cache results — correctness is easier to reason about
Chosen: A red result from the cache is checked again without the cache — the agent gets no false errors
-->

## Build and launch

There is one repository: a Rust crate for the CLI and the daemon, a C# project for the worker. The person adds the skill and uses their own .NET SDK. The skill tells the agent how to install the program: `curl … | sh` on macOS and Linux, winget on Windows.

<!-- A2UI object ref skill_scope

Where the skill is added: choice between
The person chooses: all projects or one — a trial in one project does not touch the others,
Always for all projects — one step and nothing to choose,
Always in the repository — the whole team gets it with the code
Chosen: The person chooses: all projects or one — a trial in one project does not touch the others
-->

This repository publishes only a nightly build; the winget package is assembled from it in a separate repository.

<!-- A2UI object ref dotnet_versions

.NET versions: any of
.NET 10 — the current LTS,
.NET 11 — the latest release,
.NET 8 — add it if target users stay on it after its end of support
Chosen: .NET 10 — the current LTS, .NET 11 — the latest release
-->

<!-- A2UI object ref platforms

Platforms: any of
macOS arm64 — the laptop all this is for,
Linux x64 and arm64 — CI and remote machines,
Windows — the main .NET audience on desktops
Chosen: macOS arm64 — the laptop all this is for, Linux x64 and arm64 — CI and remote machines, Windows — the main .NET audience on desktops
-->

Compatibility is proven by Roslyn's own tests on the patched build and differentially: the stock `csc` against the daemon, on commits of large open projects and on random edits from many worktrees at once. Diagnostics and output assemblies are compared with deterministic compilation enabled, on every supported platform. The target is at least 99.9%: about 3 thousand independent runs without a mismatch.

## Decisions

The architecture rests on three choices. An own Roslyn with targeted patches gives memory shared between worktrees, and its untouched checks give the same errors. A daemon with a worker per version takes in Kotlin the same way. A content-addressed cache makes a new worktree cheap. The other decisions are recorded in the blocks above together with their alternatives.

## Invariants

- A command answers before the prompt cache expires. Work that needs longer goes on in the daemon, and the answer says so and never looks like success.
- A result with the cache equals the result without it and the result of the stock compiler: `csc` for C#, a clean Gradle build for Kotlin.
- The cache key includes all declared inputs and the compiler version.
- The patches do not change the compiler's checks, lowerings, passes or public API.
- Mutable compilation state belongs to one worktree.
- A worker does not lock worktree files: analyzers and generators are loaded from a shadow copy, so building and deleting a worktree works on Windows too.
- A person never has to run `sfah`: the skill is enough.
- A skill added to one project does not change how other projects are built.
- When the daemon is unavailable, the replaced `csc` runs the stock one and the build succeeds.
- The memory of all workers fits a common budget: first the cache is evicted, then requests queue.
