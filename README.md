# Software Factory at Home

> **Mom, can we have a** <img src="docs/software-factory.png" height="24" align="top" alt="software factory">**?**
> We have <img src="docs/software-factory.png" height="24" align="top" alt="software factory"> at Home.
>
> *The* <img src="docs/software-factory.png" height="24" align="top" alt="software factory"> *at home:* 30 agents, 30 worktrees, one MacBook, one compiler daemon. AWS bill: $0.

When several coding agents work on one repository, each in its own git worktree, the compiler does the same work again for each of them. Software Factory at Home runs one background process that shares this work between the worktrees.

It is made for agents. You add a skill, and your agent (Claude Code, Codex) does the rest: it installs the program, checks and tests code with it, updates and removes it. There are no commands for you to learn.

**Status: early.** It supports C# on Linux, macOS (Apple Silicon) and Windows, and Gradle projects (Java and Kotlin) on Linux and macOS. Everything was measured on Linux only, not yet on a Mac or on Windows.

## What you get

Agents need tests. Code that compiles is not yet code that works, so an agent changes a few lines, builds them, runs the tests that cover them, and repeats this all day. How long it waits for one test, on [nopCommerce](https://github.com/nopSolutions/nopCommerce), 40 projects:

| Build and run one test | `dotnet build`, `dotnet test` | `sfah test` |
|---|--:|--:|
| First worktree | 89.6 s | **64.1 s** |
| Next worktree, one line changed | 46.5 s | **24.1 s** |
| After an edit inside one method | 19.5 s | **15.9 s** |
| After a new public method | 42.5 s | **38.8 s** |
| Memory, two agents at once, after an edit | 5.8 GB | **4.0 GB** |

Medians of 5 runs on a Linux VM with 4 cores and 16 GB. The [report](docs/memory-areas.html) has all the numbers and a calculator for your number of agents.

Between test runs an agent often only asks whether the code compiles, and a check answers that without a build:

| Find the compile errors | Full `dotnet build` | `sfah check` |
|---|--:|--:|
| First worktree | 84.6 s | **34.2 s** |
| Next worktree, one line changed | 42.1 s | **0.7 s** |
| After an edit inside one method | 13.5 s | **0.4 s** |
| Memory, two agents at once | 5.9 GB | **2.0 GB** |

One run on the same kind of VM.

These `sfah check` numbers were measured before the check ran analyzers. It runs them now, so it reports what `dotnet build` reports, and that costs time. After an edit inside a method a check repeats only what the edit can affect: it took 2.4 s on Quartz.NET against 93 s for `dotnet build`, 5.7 s on MudBlazor against 157 s, and 3.2 s on Jellyfin against 41 s ([measurements](docs/analyzers.md)).

- The agent checks C# types and analyzers without building, reusing earlier results across all worktrees ([how it works](docs/architecture.md)). Any error found from cached state is confirmed from scratch before the agent sees it.
- The C# compiler worker and build engine are compiled to native code, so the first check of a new web app takes 289 ms without JIT warm-up ([measurements](docs/native-csharp.md)). Analyzers and tasks from packages run in a .NET helper process automatically.
- Where a project pins tools with mise or Nix, `dotnet build`, `dotnet test` and `dotnet restore` on Linux run on our own engines, and an unchanged `dotnet publish` in a new worktree comes from a local store, in 3.8 s instead of 320 s on a large app ([measurements](docs/publish.md), [setup](skills/software-factory-at-home/setup.md)). Elsewhere `dotnet build`, `dotnet test` and `dotnet run` compile C# through the daemon.
- Gradle projects in Java and Kotlin on Linux and macOS share one daemon of the project's own Gradle across worktrees, reusing configuration, task outputs and compiler state ([measurements](docs/gradle-builds.md)).
- On Linux x64 the first Gradle build downloads a native Gradle executable, about 300 MB, in the background to cut cold starts ([measurements](docs/native-gradle.md), [setup](skills/software-factory-at-home/setup.md)).

Checks gain far more than tests do: a test run is mostly the time of the tests and of the build around the compiler. Both test columns were measured on this one project.

## Add it

In the folder of your project:

```
npx skills add https://github.com/CommanderTvis/software-factory-at-home/releases/download/nightly/skill.tar.gz
```

```
bunx skills add https://github.com/CommanderTvis/software-factory-at-home/releases/download/nightly/skill.tar.gz
```

Without npm or bun, Claude Code can add it by itself:

```
claude plugin marketplace add CommanderTvis/software-factory-at-home
claude plugin install software-factory-at-home@software-factory-at-home --scope project
```

With `npx` and `bunx`, add `-g` for all your projects; with `claude`, write `--scope user`. You need a .NET SDK, 10.0.404 or 11.0.100, or a JDK for Gradle. Then give your agent a task as usual.

By adding the skill you allow the agent to:

- install the program in your home folder: `~/.local/share/sfah`, a link in `~/.local/bin`, cache and logs in `~/.sfah`. It uses no sudo, does not edit your shell files, and checks the archive against its SHA-256;
- send `dotnet build` through the program in the repository it works in, your own builds there included. The files of the repository do not change, and your other repositories build as before.

On Windows the agent installs it with winget, and an administrator has to add our winget source once.

To remove it, ask your agent to remove Software Factory at Home. Then remove the skill: `bunx skills remove software-factory-at-home`, with `-g` if you added it with `-g`, or `claude plugin uninstall software-factory-at-home@software-factory-at-home`.

If you do not trust our compiler, keep the standard one in CI. We would save you little there anyway: a CI run usually starts on a clean machine, so there is nothing to reuse.

## What does not work yet

- Other versions of the .NET SDK build with the standard compiler as before, and the agent goes back to `dotnet build`.
- A change of a declaration reruns every analyzer of the project.
- A change that affects the whole solution makes the next check slow: 51 s on OrchardCore, 260 projects ([measurements](docs/first-check.md)).
- The engines behind `dotnet build`, `dotnet test` and `dotnet restore` run on Linux and macOS, not on Windows ([macOS details](docs/macos.md)).
- Gradle versions outside [versions.json](gradle/engine/patches/gradle/versions.json) run the project's own Gradle at the usual speed.
- Android projects have not been compared with the standard Gradle yet.
- The type check of Kotlin without Gradle covers only modules that hold nothing but Kotlin/JVM; other modules go through Gradle.
- Rust is only a prototype.

## Experiments

In this repository, not shipped in releases:

- Incremental and separate-object NativeAOT compilation ([ilc/](ilc/README.md), [measurements](docs/incremental-ilc.md)).
- Direct compiler from IL to a Linux executable without RyuJIT or a linker ([direct/](direct/README.md)).
- Shared crate compilation across Cargo worktrees for Rust ([rust/](rust/README.md)).
- Verus proofs of build-step reuse, worktree takeover and compiler passes ([verified/](verified/README.md)).

TypeScript is not planned: its checkers are already light enough, except in very large projects ([measurements](docs/typescript.md)).
