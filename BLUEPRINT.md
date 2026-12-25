---
id: sfah-daemon-cli-roslyn
type: goal-and-requirements
status: draft
title: "Software Factory at Home: compile daemon, CLI and Roslyn"
tags: [product, architecture, roslyn]
---
# Software Factory at Home: compile daemon, CLI and Roslyn

## Goal

One compile daemon for the whole machine and the `sfah` CLI, through which agents and builds talk to it. The user keeps many agents in git worktrees of one repository on a laptop. They need a fast type check after every edit and memory that barely grows with the number of worktrees.

The product closes two gaps. C# has no counterpart to `tsc --noEmit`, although after an edit the front end is often all an agent needs: `sfah check` provides that button and is useful from the first agent. Existing reuse knows nothing about worktrees: MSBuild skips a project only if nothing in it has changed, and every worktree pays for everything again. A cache shared between worktrees is needed from the second agent on.

The CLI is designed only for agents. A person does one thing: adds the skill, for all their projects or for a single one. Everything else, from installing the program to removing it, the agent does by following the skill.

The first adapted compiler is Roslyn (C#). The daemon and the CLI are built so that Kotlin and Rust can be added as new workers.

## System shape

```mermaid
flowchart LR
    agent["Agent: sfah check"] --> daemon
    msbuild["MSBuild: Csc task"] --> shim["sfah csc"] --> daemon
    daemon["Daemon: routing, queue, memory budget"]
    daemon --> w10["Roslyn worker, SDK 10"]
    daemon --> w11["Roslyn worker, SDK 11"]
    w10 --> c10[("Shared worker cache")]
    w11 --> c11[("Shared worker cache")]
```

The daemon owns process lifetimes and the common memory budget. A worker owns the compiler and the object cache. Everything that knows about C# lives in the worker.

## Daemon and CLI

A worker is a separate process per compiler version. Versions do not mix in one process, and a crash of an analyzer or generator does not bring the daemon down.

!control select daemon-topology
= Supervisor daemon with a worker per compiler version — one interface for all languages and isolated failures
- One .NET process with Roslyn inside — the least code while there is a single compiler
- A separate server per compiler without a common daemon — languages evolve independently

The CLI runs on every edit and every compilation, so it starts instantly. The daemon starts by itself on first use. The CLI, the daemon and the workers talk over a Unix socket on macOS and Linux and over a named pipe on Windows.

!control select core-language
= Rust, one binary for the CLI and the daemon — instant start and little memory when idle
- C# with NativeAOT — one language shared with the Roslyn worker
- Go — the simplest way to write a process supervisor

!control multi entry-points
[x] `sfah check` — type check without code generation, useful from the first agent
[x] Replacing `csc` in the ordinary build — `dotnet build` and tests use the same daemon
[x] `sfah verify` — comparison with the stock compiler, the basis of trust
[ ] MCP server — add it if agents without a terminal become a noticeable share

## Roslyn

Software Factory at Home ships its own build of Roslyn: a release tag and a small set of patches. The patches change how compilation data is stored and reused. The code of checks, lowerings and passes stays stock and the public API does not change, so analyzers and generators load unmodified. To every consumer a tree behaves as before, while inside it holds a reference to the shared root and the worktree's diff.

!control select roslyn-integration
= Own Roslyn builds with targeted patches on top of release tags — they can share between worktrees what the public API cannot
- Stock assemblies from the SDK through the public API — identical to `csc` and no cost of backports
- Contributing to upstream Roslyn — no patches to maintain if they are accepted
- Extending `VBCSCompiler` — an existing compile server and MSBuild protocol

The price of this choice is carrying the patches over to every new SDK release. The set stays small, and only latest and LTS are supported. A worker serves a project when its build matches the Roslyn version in the project's SDK; in all other cases the stock `csc` runs.

> [!IMPORTANT]
> Roslyn syntax trees are already immutable and share nodes. The memory per worktree copy goes mostly into symbols and binding, and source symbols are tied to their compilation. A measurement with 30 worktrees decides what exactly to patch and is done before the patches.

Compilation arguments come from MSBuild itself: `sfah check` runs a design-time build once, remembers the `csc` command line and asks again only after project files or the set of sources change.

!control select project-inputs
= MSBuild design-time build — exact `csc` arguments without compiling
- Binlog of the last full build — needs no separate MSBuild pass
- `MSBuildWorkspace` — a ready model of the solution and its projects

`sfah link` connects one git repository with all its worktrees. The import that installs the replacement lives at user level, so repositories stay unchanged, and it applies only to projects of the connected repositories.

!control select build-substitution
= User-level MSBuild import that sets the path to `csc` — a standard mechanism; the import itself checks which repository the project belongs to
- `Directory.Build.props` in the repository — the setting is visible to the whole team and CI
- Replacing `csc.dll` inside the SDK — also catches builds that ignore MSBuild properties

!control multi check-scope
[x] Diagnostics of declarations and method bodies — these are the type errors
[x] Source generators — without them generated types cause false errors
[x] Project settings: nullable, `NoWarn`, warnings as errors — the same verdict as the build
[ ] Analyzers — enable them if agents regularly fail on them in CI

## Shared cache

The cache is content-addressed, and paths are normalised relative to the worktree root. Separators and the case of paths follow the rules of the file system, so the key works the same way on all platforms. The same file in thirty worktrees is one entry. A project with the same inputs is compiled once.

!control select cache-key
= Content hash and relative path — identical between worktrees
- Absolute path, size and modification time — cheaper to compute, fine for a single worktree
- Git object ids — free for unchanged tracked files

!control multi shared-cache
[x] Metadata of referenced assemblies — the framework and NuGet are the same in all worktrees
[x] Syntax trees — a shared root and a diff per worktree
[x] Symbols and binding of unchanged code — the main memory cost, reachable only through patches
[x] Results of a whole compilation — an untouched project in a new worktree is free
[x] Everything that a change of project settings does not affect — language version, dependencies and options change in one worktree, the rest stays shared
[ ] Generator outputs on their own — add them if generators take a noticeable share of check time

A generator can read files and the environment beyond its declared inputs, and then a cached result goes stale. A false error is the most dangerous outcome: the agent starts repairing correct code.

!control select cached-failure-policy
= A red result from the cache is checked again without the cache — the agent gets no false errors
- All results are returned at once — minimal latency
- Projects with generators do not cache results — correctness is easier to reason about

## Build and launch

There is one repository: a Rust crate for the CLI and the daemon, a C# project for the worker. The person adds the skill and uses their own .NET SDK. The skill tells the agent how to install the program: `curl … | sh` on macOS and Linux, winget on Windows.

!control select skill-scope
= The person chooses: all projects or one — a trial in one project does not touch the others
- Always for all projects — one step and nothing to choose
- Always in the repository — the whole team gets it with the code

This repository publishes only a nightly build; the winget package is assembled from it in a separate repository.

```shell
sfah link      # install the csc replacement
sfah check     # check types
sfah verify    # compare with the stock csc
```

!control multi dotnet-versions
[x] .NET 10 — the current LTS
[x] .NET 11 — the latest release
[ ] .NET 8 — add it if target users stay on it after its end of support

!control multi platforms
[x] macOS arm64 — the laptop all this is for
[x] Linux x64 and arm64 — CI and remote machines
[x] Windows — the main .NET audience on desktops

Compatibility is proven by Roslyn's own tests on the patched build and differentially: the stock `csc` against the daemon, on commits of large open projects and on random edits from many worktrees at once. Diagnostics and output assemblies are compared with deterministic compilation enabled, on every supported platform. The target is at least 99.9%: about 3 thousand independent runs without a mismatch.

## Decisions

The architecture rests on three choices. An own Roslyn with targeted patches gives memory shared between worktrees, and its untouched checks give the same errors. A daemon with a worker per version leaves room for Kotlin and Rust. A content-addressed cache makes a new worktree cheap. The other decisions are recorded in the blocks above together with their alternatives.

## Invariants

- A result with the cache equals the result without it and the result of the stock `csc`.
- The cache key includes all declared inputs and the compiler version.
- The patches do not change the compiler's checks, lowerings, passes or public API.
- Mutable compilation state belongs to one worktree.
- A worker does not lock worktree files: analyzers and generators are loaded from a shadow copy, so building and deleting a worktree works on Windows too.
- A person never has to run `sfah`: the skill is enough.
- A skill added to one project does not change how other projects are built.
- When the daemon is unavailable, the replaced `csc` runs the stock one and the build succeeds.
- The memory of all workers fits a common budget: first the cache is evicted, then requests queue.
