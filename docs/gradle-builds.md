# Gradle builds for many worktrees

`sfah gradle` runs a project's own build scripts and plugins in a patched Gradle 9.9.4. One process serves all worktrees of a repository, and a worktree takes from its neighbours what they have already done. The tables compare it with stock Gradle at its best settings (build cache, configuration cache, parallel, warm daemon) on 4 cores with a 14 GB limit. Every cell is stock → `sfah gradle`, the median of all runs.

## Nothing changed

The bar is 5 s for the whole command, whatever the size of the project. The largest project here is first. "New worktree" is another worktree with the same files, never built. Both sides run with Gradle's own build cache on, so with the outputs deleted and in a new worktree the test itself does not run: its result comes from that cache, with stock Gradle and with ours. In all tables with an edit the tests run.

| Project | Same worktree | Outputs deleted | New worktree |
|---|---|---|---|
| OpenTelemetry Java instrumentation, over 600 modules | 1.4 s → 0.70 s | 18 s → 2.2 s | 23 s → 2.7 s |
| Spring Boot service, Java (PetClinic) | 0.97 s → 0.21 s | 1.1 s → 0.38 s | 3.4 s → 1.8 s |
| Java library, 30 modules (resilience4j) | 0.92 s → 0.24 s | 2.4 s → 0.87 s | 2.5 s → 0.41 s |
| Kotlin/JVM library, 20 modules (ktlint) | 1.2 s → 0.54 s | 3.3 s → 1.2 s | 3.1 s → 0.81 s |
| Spring Boot service, Kotlin, one large module | 8.3 s → 6.1 s | 6.4 s → 5.3 s | 8.6 s → 5.9 s |

The same after the background process was stopped, so that the command has to start it first:

| Project | Same worktree | Outputs deleted | New worktree |
|---|---|---|---|
| OpenTelemetry Java instrumentation, over 600 modules | 8.5 s → 8.6 s | 41 s → 9.0 s | 46 s → 8.8 s |
| Spring Boot service, Java (PetClinic) | 6.2 s → 5.2 s | 6.3 s → 5.4 s | 13 s → 10 s |
| Java library, 30 modules (resilience4j) | 5.7 s → 6.0 s | 13 s → 9.5 s | 12 s → 6.0 s |
| Kotlin/JVM library, 20 modules (ktlint) | 7.3 s → 7.4 s | 16 s → 11 s | 16 s → 7.5 s |
| Spring Boot service, Kotlin, one large module | 12 s → 19 s | 13 s → 13 s | 20 s → 20 s |

18 of 30 cases are above 5 s, each of them a defect: Spring Boot service, Kotlin, one large module, new worktree after a restart: 20 s; Spring Boot service, Kotlin, one large module, same worktree after a restart: 19 s; Spring Boot service, Kotlin, one large module, outputs deleted after a restart: 13 s; Kotlin/JVM library, 20 modules (ktlint), outputs deleted after a restart: 11 s; Spring Boot service, Java (PetClinic), new worktree after a restart: 10 s; Java library, 30 modules (resilience4j), outputs deleted after a restart: 9.5 s; OpenTelemetry Java instrumentation, over 600 modules, outputs deleted after a restart: 9.0 s; OpenTelemetry Java instrumentation, over 600 modules, new worktree after a restart: 8.8 s; OpenTelemetry Java instrumentation, over 600 modules, same worktree after a restart: 8.6 s; Kotlin/JVM library, 20 modules (ktlint), new worktree after a restart: 7.5 s; Kotlin/JVM library, 20 modules (ktlint), same worktree after a restart: 7.4 s; Spring Boot service, Kotlin, one large module, same worktree: 6.1 s; Java library, 30 modules (resilience4j), new worktree after a restart: 6.0 s; Java library, 30 modules (resilience4j), same worktree after a restart: 6.0 s; Spring Boot service, Kotlin, one large module, new worktree: 5.9 s; Spring Boot service, Java (PetClinic), outputs deleted after a restart: 5.4 s; Spring Boot service, Kotlin, one large module, outputs deleted: 5.3 s; Spring Boot service, Java (PetClinic), same worktree after a restart: 5.2 s.

A configuration is shared only after a proof, which runs while the machine is idle after the first build and took up to 49 s (OpenTelemetry Java instrumentation, over 600 modules). A new worktree that builds earlier configures itself, as with stock Gradle.

## One line changed, build, a few tests

Time until the last of the worktrees is done, each with an edit of its own:

| Project | 1 worktree | 2 worktrees | 4 worktrees | 8 worktrees |
|---|---|---|---|---|
| OpenTelemetry Java instrumentation, over 600 modules | 3.9 s → 3.5 s | 7.2 s → 7.0 s | 19 s → 14 s | 71 s → 31 s |
| Spring Boot service, Java (PetClinic) | 14 s → 11 s | 25 s → 20 s | 59 s → 41 s | 138 s → 77 s |
| Java library, 30 modules (resilience4j) | 2.7 s → 1.9 s | 4.8 s → 3.6 s | 15 s → 7.4 s | 39 s → 15 s |
| Kotlin/JVM library, 20 modules (ktlint) | 5.8 s → 4.5 s | 11 s → 8.2 s | 30 s → 16 s | 74 s → 32 s |
| Spring Boot service, Kotlin, one large module | 8.1 s → 6.4 s | 13 s → 12 s | 40 s → 25 s | 92 s → 48 s |

Peak memory of all processes together during those steps, and the number of Gradle processes at the end with the most worktrees:

| Project | 1 worktree | 2 worktrees | 4 worktrees | 8 worktrees | Processes |
|---|---|---|---|---|---|
| OpenTelemetry Java instrumentation, over 600 modules | 3.7 GB → 1.8 GB | 5.0 GB → 2.1 GB | 9.2 GB → 2.6 GB | 11.4 GB → 3.5 GB | 6 → 1 |
| Spring Boot service, Java (PetClinic) | 2.1 GB → 1.8 GB | 3.6 GB → 2.0 GB | 7.0 GB → 2.2 GB | 10.4 GB → 2.7 GB | 8 → 1 |
| Java library, 30 modules (resilience4j) | 1.0 GB → 0.8 GB | 1.7 GB → 0.8 GB | 3.2 GB → 0.9 GB | 5.1 GB → 1.2 GB | 8 → 1 |
| Kotlin/JVM library, 20 modules (ktlint) | 2.5 GB → 2.5 GB | 3.9 GB → 2.6 GB | 7.2 GB → 3.4 GB | 12.0 GB → 4.0 GB | 5 → 1 |
| Spring Boot service, Kotlin, one large module | 4.1 GB → 4.4 GB | 5.5 GB → 4.6 GB | 8.4 GB → 5.0 GB | 12.7 GB → 7.1 GB | 6 → 1 |

The target was half of stock's time for one worktree. No project reaches it; the split below shows what the rest is. The slowest group of 8 is Spring Boot service, Java (PetClinic): 77 s, against a target of 240 s. From 1 to 4 worktrees each further one adds 1.8 GB → 0.3 GB (OpenTelemetry Java instrumentation, over 600 modules), 1.6 GB → 0.1 GB (Spring Boot service, Java (PetClinic)), 0.7 GB → 0.1 GB (Java library, 30 modules (resilience4j)), 1.6 GB → 0.3 GB (Kotlin/JVM library, 20 modules (ktlint)), 1.4 GB → 0.2 GB (Spring Boot service, Kotlin, one large module). A dash means that stock ran out of the 14 GB.

## The first edit in a new worktree

A neighbour is built, the new worktree has one changed line. The first build on the machine, with an empty cache and without a neighbour, stands beside it.

| Project | New worktree, one line changed | First build of all |
|---|---|---|
| OpenTelemetry Java instrumentation, over 600 modules | 30 s → 9.8 s | 310 s → 315 s |
| Spring Boot service, Java (PetClinic) | 21 s → 14 s | 55 s → 44 s |
| Java library, 30 modules (resilience4j) | 5.3 s → 2.9 s | 29 s → 30 s |
| Kotlin/JVM library, 20 modules (ktlint) | 27 s → 23 s | 125 s → 121 s |
| Spring Boot service, Kotlin, one large module | 49 s → 51 s | 145 s → 170 s |

The target was 5 s plus the work of the edit itself. Above it: OpenTelemetry Java instrumentation, over 600 modules (9.8 s, the edit alone 3.5 s), Kotlin/JVM library, 20 modules (ktlint) (23 s, the edit alone 4.5 s), Spring Boot service, Kotlin, one large module (51 s, the edit alone 6.4 s).

## Where the time of a step goes

One worktree, warm, from Gradle's own log of operations. "Ours" is Gradle, the start of processes, compilers and the search for tests. "Theirs" is the tests themselves and tasks whose class belongs to a plugin.

| Project |  | client | configuration | compilers | test JVM | finding tests | rest of Gradle | theirs: tests | theirs: plugins |
|---|---|---|---|---|---|---|---|---|---|
| OpenTelemetry Java instrumentation, over 600 modules | stock | 0.55 s | 0.18 s | 0.93 s | 0.67 s | 0.70 s | 0.41 s | 0.21 s | 0.00 s |
|  | `sfah gradle` | 0.06 s | 0.18 s | 0.99 s | 0.75 s | 0.65 s | 0.59 s | 0.25 s | 0.00 s |
| Spring Boot service, Java (PetClinic) | stock | 0.69 s | 0.08 s | 0.89 s | 0.81 s | 0.77 s | 0.40 s | 0.96 s | 8.7 s |
|  | `sfah gradle` | 0.06 s | 0.08 s | 0.69 s | 0.70 s | 0.57 s | 0.34 s | 0.83 s | 6.9 s |
| Java library, 30 modules (resilience4j) | stock | 0.70 s | 0.08 s | 0.06 s | 0.77 s | 0.69 s | 0.14 s | 0.21 s | 0.00 s |
|  | `sfah gradle` | 0.05 s | 0.08 s | 0.06 s | 0.68 s | 0.57 s | 0.15 s | 0.20 s | 0.00 s |
| Kotlin/JVM library, 20 modules (ktlint) | stock | 0.72 s | 0.11 s | 0.76 s | 1.4 s | 2.2 s | 0.22 s | 0.00 s | 0.00 s |
|  | `sfah gradle` | 0.06 s | 0.11 s | 0.73 s | 0.60 s | 1.4 s | 0.23 s | 1.1 s | 0.00 s |
| Spring Boot service, Kotlin, one large module | stock | 0.68 s | 0.09 s | 1.5 s | 0.88 s | 4.3 s | 0.15 s | 0.00 s | 0.00 s |
|  | `sfah gradle` | 0.11 s | 0.10 s | 1.6 s | 0.90 s | 3.2 s | 0.16 s | 0.00 s | 0.00 s |

Tasks of plugins that take 0.1 s or more: `:processTestAot` of Spring Boot service, Java (PetClinic), class `org.springframework.boot.gradle.tasks.aot.ProcessTestAot`, 6.9 s.

The time of parallel tasks is divided between them, so every row adds up to the whole step. The log itself costs time, therefore the sums are a little above the tables before.

## How it works

- The command is a small native program. It sends the build to the running Gradle process over a local socket. It uses a protocol of its own, not that of stock Gradle's client, because that one is made of serialized Java objects. The first build of a process and unusual cases go through stock Gradle's client.
- One process builds for all worktrees, one build after another. A second process starts only for other JVM settings or for a build that is started by a build. If less than 4 GB is free, builds of different processes wait for each other, at most 60 s.
- A configuration (what Gradle remembers after running the build scripts) is stored without the folder's path. Before a neighbour may use it, two copies of the worktree in different folders are configured, and their results have to be equal except for the path. Everything the build scripts read is checked again at every use.
- An output is taken from a neighbour when all inputs are equal and the author of the task promises that the declared inputs are complete: the task is cacheable, or it is only not worth caching. If an input contains the path of the worktree, the task has to give the same bytes twice, in two folders. An output that contains the path of its worktree is never shared.
- Tests, `Exec`, `JavaExec` and verification tasks of plugins never take a result from a neighbour, because they can depend on the clock, the network or files that nobody declared. A test is skipped only where stock Gradle skips it: its inputs have not changed in this worktree, or the user has switched on Gradle's own build cache and it has the result.
- A process for the next tests starts in advance and waits with Gradle's own classes loaded. It is used only if command, environment and every file on its class path are the same as when it started. A process never runs tests twice.

## Is the result the same?

`mise run gradle:verify` makes random edits in three worktrees that take work from each other and compares each step with a clean stock build of the same files under the same path: exit code, task outcomes, messages, test results and every output file. 20 projects, 16 of them other open projects with their own plugins, 384 steps, 684,642 file comparisons, no difference. 375 files could not be compared byte for byte, because stock Gradle does not repeat them itself. Lines of test reports are compared without their order, because tests that run at the same time are written in any order.

In 24 steps files were missing that stock Gradle's own cache does not return either. In 6 steps class files differed from a clean build but were byte for byte what stock Gradle's incremental compiler writes after the same edit.

14 bugs were planted into the engine one at a time, among them stale outputs, a wrong path and success where stock fails. The comparison found 14 of them.

The subjects of [`verify.json`](../gradle/engine/verify.json). Gradle is the version the subject is compared with, JDK the one Gradle runs on.

| Subject | Gradle | JDK | Runs tests | Known obstacle or limit |
|---|---|---|---|---|
| traps | 9.9.4 | 25 | yes |  |
| sample | 9.9.4 | 25 | no | The sample has no tests |
| java | 9.9.4 | 25 | yes |  |
| service | 9.9.4 | 25 | no | No test task tried: the test sources are one large module |
| detekt | 9.9.4 | 25 | yes | Settings name a remote build cache |
| shadow | 9.9.4 | 25 | yes |  |
| ktlint | 9.9.4 | 27 | yes | Gradle runs on JDK 27 |
| turbine | 9.9.4 | 25 | yes |  |
| nullaway | 9.9.4 | 25 | no | No test task tried |
| rxjava | 9.9.4 | 25 | no | No test task tried: the test sources are large. Needs a JDK 26 toolchain |
| mockito | 9.9.4 | 25 | no | A filtered test task could be added, not tried |
| micrometer | 9.9.4 | 25 | yes |  |
| versions | 9.9.4 | 25 | yes |  |
| sshj | 9.9.4 | 25 | yes |  |
| archunit | 9.9.4 | 25 | no | A filtered test task could be added, not tried |
| graphql-java | 9.9.4 | 25 | no | No test task tried: the test sources are large |
| dataloader | 9.9.4 | 25 | yes |  |
| pipelineunit | 9.9.4 | 25 | yes |  |
| dgs | 9.9.4 | 25 | yes |  |
| resilience4j | 9.9.4 | 25 | yes |  |
| exposed | 8.14.4 | 21 | no | No test task tried: most tests are in modules for database servers |
| testcontainers | 8.14.3 | 21 | no | No test task tried: most tests need Docker. Settings name a remote build cache |
| grpc | 8.14.6 | 21 | yes |  |
| jelu | 8.14.5 | 21 | no | A filtered test task could be added, not tried |
| smbj | 8.13 | 21 | yes |  |
| maestro | 8.13 | 21 | yes | Module maestro-android applies the Android plugin, so the build may need an Android SDK; not checked |
| nebula-9.7 | 9.7.0 | 17 | yes |  |
| profiler-9.7 | 9.7.1 | 17 | no | The build scripts download IntelliJ IDEA: a 1.5 GB archive and 1.4 GB more in each Gradle home, three of them in one comparison. May not fit 14 GB of disk |
| zuul-9.6 | 9.6.1 | 21 | yes |  |
| turbine-9.3 | 9.3.1 | 25 | yes |  |
| graphql-java-9.3 | 9.3.1 | 21 | no | No test task tried: the test sources are large |
| turbine-9.2 | 9.2.1 | 25 | yes |  |
| turbine-9.1 | 9.1.0 | 25 | yes |  |
| shadow-9.1 | 9.1.0 | 21 | no | A filtered test task could be added, not tried |
| turbine-9.0 | 9.0.0 | 21 | yes |  |
| roaringbitmap-9.0 | 9.0.0 | 21 | no | A filtered test task could be added, not tried |

## What is still left to stock Gradle

- Configuring: 201 of 320 steps after the first one ran the build scripts, because one of them had changed, because the project does not support the configuration cache, or because the proof had failed or was not finished. A proof fails, for example, when a script writes a time, a random number or the name of its folder into the configuration.
- Tests and other checks, tasks that declare no inputs or outputs, and tasks that do not promise complete inputs: they run in every worktree.
- Builds without Gradle's build cache, which is Gradle's default, get no outputs of tasks from neighbours. Compilers still start from the nearest state.
- Tests with a Java agent other than JaCoCo's start a new process, and so does the first test run after another module's jar has changed while JaCoCo is on.
- Folders whose path has characters outside `A-Z a-z 0-9 / . _ ~ + -` do not share configurations.
- Projects pinned to a Gradle version that is not covered are built by their own Gradle, and the command says so. Covered are all releases of 8.13, 8.14, 9.0, 9.1, 9.2, 9.3, 9.6, 9.7, 9.8, 9.9.

## Repeat it

On Linux x64 with 4 cores and 16 GB: `mise run gradle:measure` repeats the tables, with `-- --clean` the clean builds, with `-- --hits` the full-hit subjects, `mise run gradle:verify` the comparison, with `-- --bugs` the planted bugs. On macOS and Linux: `mise run gradle:test` runs the cross-platform end-to-end checks. `mise run gradle:report -- --check` checks this page against the data in [`gradle/engine/results`](../gradle/engine/results).
