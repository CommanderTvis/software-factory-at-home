# Gradle dependencies through the daemon

Measures and checks the part of Software Factory at Home that brings Gradle its dependencies. The engine is in `src/maven/`. The results are in [docs/gradle-restore.md](../../docs/gradle-restore.md).

## Commands

| Command | What it does |
|---|---|
| `mise run gradle:restore:install` | Downloads the pinned Gradle versions and JDKs of `tools.json` and compares their SHA-256 |
| `mise run gradle:restore:measure` | Measures stock Gradle and the engine in six cases, several hours. `-- --subject <name> --save` measures one project and keeps the rows of the others; `--case <name>` narrows it to one case |
| `mise run gradle:restore:rivals` | Measures uv and Bun through the same mirror |
| `mise run gradle:restore:verify` | Compares every configuration with stock Gradle on random builds, checks that no name reaches a repository the build keeps it from, and looks for the planted bugs. `--first`, `--seeds` and `--fault` with `--save` replace only their own rows |
| `mise run gradle:restore:verify -- --real --subject <name>` | The same on one open project of `verify-subjects.json`. It installs the Gradle version and the JDKs it needs, starts its own mirror and fills it from the public repositories, so a clean Linux x64 machine is enough. `--save` writes `results/real/<name>.tsv` with its passport |
| `mise run gradle:restore:verify -- --engine` | The same through `sfah gradle` with `SFAH_MAVEN=on` |
| `mise run gradle:restore:verify -- --crowd` | Many worktrees at once, a killed daemon, a damaged store, offline mode, `sfah gradle` with the loader on and off |
| `mise run gradle:restore:report` | Rebuilds the document from `results/`; `-- --check` only compares it |

Everything downloaded goes to `artifacts/gradle/restore/`. The measurement needs Linux x64 with cgroup v1, root and 16 GB.

## The parts

- `mirror.cs` stands between Gradle and the internet. It records every answer once and repeats it at the bandwidth and delay it is told. In a measurement it never goes to the internet. A question it has no recorded answer to stops the measurement; run the same with `--online` once to record it.
- `subjects.json` lists the measured projects, `verify-subjects.json` the compared ones, all pinned by commit.
- `gradle/resolve.init.gradle` adds a task that resolves every configuration of every project and writes down the graph, the files and their checksums.
- `hook/Hook.java` is the small part that runs inside Gradle. It asks the daemon for files, names the repositories of a configuration, never reads the configuration itself, and lets Gradle's own filters judge every name the daemon wants to send.
- `lib/Invented.cs` makes random repositories and builds that use every kind of dependency declaration, including broken ones.
- `src/maven/fault.rs` holds the planted bugs. They exist only in a build with the cargo feature `faults`.
