# software-factory-at-home

> **Mom, can we have a software factory?**
> We have a software factory at home.
>
> *The software factory at home:* 30 agents, 30 worktrees, one MacBook, one compiler daemon. AWS bill: $0.

**Status: early.** C# works from source. Kotlin and Rust are still waiting. There is no published build yet, and numbers in [brackets] are blanks to fill from real runs.

TypeScript got its 10x compiler. Kotlin, C# and Rust are still waiting.

30 agents in 30 worktrees of one repo differ by a few files. The toolchain compiles the whole thing 30 times, the laptop swaps to death, and someone sells you a VM per agent. This project fixes the compiler instead.

It's a compiler daemon and a short skill. The factory is whatever agent you already have.

## What works today

- `sfah check`: a type check for C#, which never had a convenient one. No build first. An agent hears about a type error after the edit that caused it, not an hour later from CI.
- One daemon, with a cache shared between worktrees. A project you didn't touch is not compiled again, in the second worktree or the thirtieth.
- `sfah link`: ordinary `dotnet build` in one git repository, with all its worktrees, compiles through the same daemon. If the daemon can't, stock `csc` does. Your other repositories build as before.
- `sfah verify`: compiles with stock `csc` and with Software Factory at Home and compares. [0] mismatches in [N] edit sequences.
- After an edit, only the changed files and the files that use a changed name are checked again, across projects too. If that finds an error, the project is checked again without the cache before you hear about it.
- `sfah doctor`, `status`, `stop`, `unlink`, `uninstall`.
- A skill that installs all this and tells agents to only type-check while they work, and to build only to run tests or to ship an artifact. [How it was tested](docs/skill-evaluation.md). [How the daemon works](docs/architecture.md).

## What does not

- Kotlin and Rust. Planned. Maybe Swift.
- SDKs other than .NET 10.0.404 and 11.0.100. Others build with stock `csc` as before, and `sfah check` says it can't (exit 2).
- Analyzers. `check` runs source generators and the compiler's own diagnostics, not analyzers, so a build that treats their warnings as errors can still fail.
- Edits to files that every project imports, and the first change of a package version. MSBuild has to plan the whole solution again: about 50 seconds on OrchardCore (224 projects, 4 cores). An added, moved or deleted source file updates the plan in 0.1 to 0.3 seconds without MSBuild, an edit of one project file in 3 to 7 seconds.
- A published build. The nightly workflow, the skill and the installer it runs are ready but have no address yet, and the Homebrew formula is a draft.
- Windows without your help. The winget package has no id yet, and its source has to be added once by an administrator.
- Windows and macOS are targets. This README was tried on Linux x64 only.
- Speed and memory numbers: [seconds for a check after an edit], [MB per extra worktree].

TypeScript is not here because its checkers are already light enough, except in very large projects ([measurements](docs/typescript.md)).

## Install

You add the skill. Your agent (Claude Code, Codex) does the rest: it installs the program on its first C# task, checks with it, updates and removes it. You never run `sfah`.

Not published yet. Once the nightly build runs, for one project, in its folder:

```
bunx skills add <this repo>/releases/download/nightly/skill.tar.gz
```

For all your projects, add `-g`. `npx` works like `bunx`.

By adding the skill you let the agent install the program in your home folder: `~/.local/share/sfah`, a link in `~/.local/bin`, cache and logs in `~/.sfah`. No sudo, no edits to your shell files, and the archive is checked against its SHA-256. You also let it route `dotnet build` through the daemon in the repository it works in. That includes your own builds there. Files of the repository don't change, and other repositories aren't touched. You bring your own .NET SDK.

To get rid of it, ask your agent to remove Software Factory at Home, then remove the skill: `bunx skills remove software-factory-at-home`, with `-g` if you added it with `-g`.

If you don't trust our compiler, keep the stock one in CI. We would save you little there anyway: a CI run usually starts on a clean machine, so there is nothing to reuse.

## Build from source

This part is for developers of Software Factory at Home. You need git, and nothing else has to be installed first: `scripts/mise` downloads a pinned [mise](https://mise.jdx.dev), checks its SHA-256, and mise brings Rust and both .NET SDKs. It all stays in mise's own folder.

```
git clone <this repo> software-factory-at-home
cd software-factory-at-home
scripts/mise trust
scripts/mise install
scripts/mise run build
```

On Windows type `scripts\mise` instead, from cmd or PowerShell. Rust there also needs the linker from Visual Studio Build Tools (the C++ workload). If you already have mise, use it as usual.

The result is `artifacts/dist/bin/sfah`, with its workers next door in `artifacts/dist/libexec`. Keep them together.

To try your build with an agent, put `artifacts/dist/bin` in PATH and add the skill from the checkout: `bunx skills add <checkout>`. The agent finds `sfah` in PATH and installs nothing.
