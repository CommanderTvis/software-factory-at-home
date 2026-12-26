# Kotlin in many worktrees

How much of the Kotlin compiler's work can be reused between git worktrees of one repository: a measurement of Gradle, and a prototype that answers "does it compile" without Gradle. The results are in [docs/kotlinc-worktrees.md](../docs/kotlinc-worktrees.md), every measured row is in [results.md](results.md).

Nothing here is part of Software Factory at Home yet. The prototype needs no compiler patches.

## Commands

| Command | What it does |
|---|---|
| `mise run kotlin:check -- <worktree>` | Checks a Kotlin/JVM project with the prototype. The worker stays running; `-- --stop` ends it. Exit code 2 means "not supported, run Gradle" |
| `mise run kotlin:verify` | Applies a series of edits in three worktrees and compares every answer with a clean Gradle build, then repeats it with each planted bug |
| `mise run kotlin:measure` | Repeats the measurement, several hours. Linux x64 with cgroup v1, root and 16 GB |
| `mise run kotlin:report` | Rebuilds both documents from `results/`; `-- --check` only compares them |

Clones, JDKs and caches go to `~/.cache/sfah-kotlin`; `SFAH_KOTLIN_WORK` moves them.

## The parts

- `subjects.json`: the measured projects, pinned by commit, and the edits made to them.
- `measure.cs`, `lib/`: the measurement. Everything runs in one control group with a 14 GB limit. Memory is the sum of PSS over all processes at one moment, so a page shared by several processes counts once.
- `worker/`: the prototype. A Java process that hosts the compiler through the public Build Tools API and speaks the protocol of our Roslyn worker. `plan.init.gradle` asks Gradle for the compiler arguments once.
- `sample/`: a small three-module project and 44 edits for `verify.cs`. Each edit is there because it can fool a cache: a changed constant, a member that wins over an extension, two functions with one signature in different files.

## How a check works

1. **Plan.** The worker needs the compiler arguments, class path and source folders of each module. It asks Gradle once and keeps the answer until any file in the repository changes other than a Kotlin or Java source in a known source folder.
2. **States.** For each module it keeps up to eight states. A state is the compiled classes plus the compiler's own incremental data, stored under a hash of the sources, the options, the libraries and the visible part of the modules it depends on.
3. **Nearest state.** A worktree with the same content gets the stored answer. Otherwise the nearest state is copied, whichever worktree it came from, and the compiler's incremental mode compiles the difference.
4. **Doubt means a full compile.** See below.

## Where the incremental answer is not trusted

- When it finds errors, the incremental compiler stops after the first round and may miss some. The module is compiled whole, unless the edit stays inside function bodies, where it cannot break other files.
- It does not notice that a new declaration conflicts with one in an untouched file. Files that declare the same top-level names are compiled together.
- It prints warnings only for the files it recompiled. The worker keeps the others from the earlier state.
- If a source changes while it is being compiled, the answer is thrown away and the check starts again.

The worker refuses, and Gradle has to answer, when a module has Java sources next to Kotlin, KSP or kapt, sources generated from other sources, or compiler options that point inside the worktree.
