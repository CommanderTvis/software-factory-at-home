# Kotlin in many worktrees

How much of the Kotlin compiler's work can be reused between git worktrees of one repository: a measurement of Gradle, and the worker that answers "does it compile" without Gradle. The measured data is in `results/`.

The worker is part of Software Factory at Home: `sfah check` uses it. Everything else here measures and tests it. It needs no compiler patches.

It accepts Kotlin 2.4 and newer. A build with an older compiler goes to Gradle.

## Commands

| Command | What it does |
|---|---|
| `mise run kotlin:check -- <worktree>` | Checks a Kotlin/JVM project with the worker alone, without the daemon. The worker stays running; `-- --stop` ends it. Exit code 2 means "not supported, run Gradle" |
| `mise run kotlin:verify` | Applies a series of edits in three worktrees and compares every answer with a clean Gradle build, then repeats it with each planted bug. The worker is restarted on the way and its states on disk are damaged |
| `mise run kotlin:verify-cli` | Compares the built `sfah check` with a clean Gradle build: restarts, damaged states, refusals, C# next to Kotlin |
| `mise run kotlin:traps` | Runs the cases where the worker once answered wrongly, one file each in `traps/`. The answer has to match a clean Gradle build or be a refusal. `-- --only <name>` runs one; about a quarter of an hour for all |
| `mise run kotlin:plugins` | Measures what the compiler plugin rule below costs on the service project |
| `mise run kotlin:coverage` | Counts how many popular projects each refusal hits |
| `mise run kotlin:measure` | Repeats the measurement, several hours. Linux x64 with cgroup v1, root and 16 GB |

Clones, JDKs and caches go to `~/.cache/sfah-kotlin`; `SFAH_KOTLIN_WORK` moves them.

## The parts

- `subjects.json`: the measured projects, pinned by commit, and the edits made to them.
- `measure.cs`, `lib/`: the measurement. Everything runs in one control group with a 14 GB limit. Memory is the sum of PSS over all processes at one moment, so a page shared by several processes counts once.
- `worker/`: the worker, called the prototype in the measurement. A Java process that hosts the compiler through the public Build Tools API and speaks the protocol of our Roslyn worker. `plan.init.gradle` asks Gradle for the compiler arguments, `inputs.init.gradle` for what the build scripts read, `check.init.gradle` compiles everything when Gradle has to answer.
- `sample/`: a small three-module project and 51 edits for `verify.cs`. Each edit is there because it can fool a cache: a changed constant, a member that wins over an extension, two functions with one signature in different files.

## How a check works

1. **Plan.** The worker needs the compiler arguments, class path and source folders of each module. It asks Gradle once, together with the list of files, folders and variables the build scripts read, which Gradle records for its configuration cache. It asks again when one of those changes, or when a file that is not a Kotlin source appears or disappears. If the list is not complete, any change to such a file is enough.
2. **States.** For each module it keeps up to eight states. A state is the compiled classes plus the compiler's own incremental data, stored under a hash of the sources, the options, the libraries and the visible part of the modules it depends on. States and plans are also on disk, with a checksum of every file, so they survive a restart and a damaged one is not used.
3. **Nearest state.** A worktree with the same content gets the stored answer. Otherwise the nearest state is copied, whichever worktree it came from, and the compiler's incremental mode compiles the difference.
4. **Doubt means a full compile.** See below.

## Where the incremental answer is not trusted

- When it finds errors, the incremental compiler stops after the first round and may miss some. The caller either gets these first errors with a mark that the list may be incomplete, or asks for the full list, and then the module is compiled whole. An edit inside function bodies cannot break other files, so its list is always full.
- It follows what the compiler itself reads, not what compiler plugins look at in other files. In a module with compiler plugins, an edit that other files can see compiles the module whole. An edit inside function bodies stays incremental. The cost, measured with `mise run kotlin:plugins`, is in `results/service.plugins.tsv`: a new public function takes 34 s with the rule and 1.9 s without it.
- It prints warnings only for the files it recompiled. The worker keeps the others from the earlier state.
- If a library file is replaced under the same name, a new compiler instance is started: the old one keeps the previous file open.
- If a source changes while it is being compiled, the answer is thrown away and the check starts again.

## What still goes to Gradle

The worker refuses these, `sfah check` runs Gradle and says so. One module of this kind sends the whole build to Gradle. The list is not going to be worked off: building Kotlin without Gradle is a non-goal. Such projects become fast by a faster Gradle, in which the Kotlin compile tasks start from the work of other worktrees. A wrong answer of the worker is still a bug to fix.

These builds are left to Gradle too, because Gradle does something there that the compiler never hears of:

- The compiler is older than Kotlin 2.4. Its messages arrive another way, and the incremental compiler of 2.3 can loop or overwrite classes of other files.
- The build script adds its own `doFirst` or `doLast` to a `compileKotlin` task.
- A task that does something but declares no outputs runs directly before `compileKotlin`: it may change sources or fail the build.
- A module reads the jar of a neighbour that may differ from the neighbour's classes: the `jar` task has added actions, includes, excludes or copy actions, or a task without outputs finalizes it.
- Java and Kotlin target different JVM versions and the build treats that as an error.
- The build selects sources itself, so that they are not every `.kt` file of the source folders. Until a file is left out, such a build is accepted, and the plan is asked for again after every edit in those folders.

The counts are from `mise run kotlin:coverage`: 96 Gradle builds among the 100 most starred Kotlin repositories on GitHub ([data](results/coverage.tsv)). They come from file lists and build files, without running the builds, so they are estimates, and one project can have several causes.

| Cause | Projects | The only counted cause in | Why the worker refuses |
|---|---|---|---|
| Android | 86 | 10 | Tasks are named after build variants, and resource classes are generated |
| KSP | 48 | 2 | The generator reads sources, so its output cannot be part of the plan |
| Java next to Kotlin | 44 | 1 | Nothing compiles the Java files or tracks what Kotlin sees of them |
| Multiplatform | 28 | 0 | Shared source sets are compiled for several targets, and only the JVM one has this incremental state |
| kapt | 13 | 0 | As KSP, and it needs Java stubs first |

None of these causes applies to 3 of the 96 projects. With Java, KSP and kapt done it would be 8, with Android too 68, with Multiplatform all 96.
These causes are not counted, because file lists do not show them:

- Sources generated from other sources by any other task.
- A compiler option with a path inside the worktree: nobody watches the file it names.
- A library file or an unusual jar inside the repository on the class path.
- Everything in the list above: the old compiler, the build's own actions and tasks, changed jars, JVM targets and selected sources.
- A Gradle build in a subfolder that uses files of the repository outside that folder: its plan would hold full paths of one worktree.
- Windows, where the worker does not run, and machines without a JDK 21 or newer.
