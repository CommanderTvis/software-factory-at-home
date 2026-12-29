# Kotlin tasks of Gradle in a new worktree

In `sfah gradle` a Kotlin compile task that has never run in a worktree does not start from nothing. It takes the outputs and the incremental state that the nearest worktree left, and the project's own Kotlin plugin compiles only the difference. The build scripts do not change. [gradle/engine/kotlin](../gradle/engine/kotlin/README.md) says how.

## One line changed, compile, one test

This section waits for a measurement with the label `after` in `gradle/engine/kotlin/results`: `mise run gradle:kotlin:measure -- --label after`.

## Is the answer the same

Random edits in three worktrees: bodies, signatures, inferred types, constants, inline functions, new, deleted and moved files, compiler options, library versions, type errors. Android projects get views, layouts, strings and commits as well. `plugins` and `older` are fixed lists of edits on which incremental Kotlin is known to go wrong, each in a new worktree. Half of the random steps wipe the worktree first, so it has only the states of the others. After each step classes, generated sources, messages, test results and the exit code are compared with a clean stock build of the same files.

| Project | What it has | Steps | Differences | From another worktree | From its own state | Whole | Refused |
|---|---|---|---|---|---|---|---|
| kotlin-traps | Kotlin 2.5.0, KSP 2.3.16, kapt, Java | 26 | 0 | 141 | 10 | 19 | 39 |
| plugins | Kotlin 2.5.0, nine compiler plugins | 66 | 1 | 53 | 0 | 51 | 0 |
| older | Kotlin 2.3.21, edits on which incremental Kotlin is known to fail | 49 | 0 | 70 | 0 | 15 | 0 |
| moshi | KSP 2.3.9, Java | 12 | 0 | 7 | 3 | 7 | 0 |
| awesome-kotlin | Kotlin 2.4.21, KSP 2.3.14, serialization, all-open | 12 | 0 | 15 | 5 | 2 | 0 |
| kuvasz | Kotlin 2.5.0, kapt, all-open | 12 | 0 | 14 | 6 | 7 | 9 |
| turbine | Kotlin 2.4.20, multiplatform | 12 | 0 | 8 | 3 | 2 | 0 |
| jelu | Kotlin 2.2.0, kapt, Spring and JPA plugins | 12 | 0 | 16 | 7 | 3 | 3 |

The last four columns count runs of tasks. The first build of every series is in "whole".

Why a task did not start from a state, after the first build, by the number of cases:

| Reason | Cases |
|---|---|
| kapt needs the compiled classes of its own state | 45 |
| no state | 26 |
| a declaration has changed, and a compiler plugin may link files | 11 |
| other modules have changed, and a compiler plugin may link files | 6 |
| annotations have changed, and this compiler does not follow them | 4 |
| two files declare one class | 4 |
| an annotation class has changed, and a compiler plugin looks at annotations | 3 |
| the taken state was damaged | 3 |
| its outputs overlap with other tasks | 1 |
| the nearest state is far | 1 |

## Planted mistakes

Each is put into the engine, and the fixed part of the check has to find it.

| Mistake | Found at |
|---|---|
| the state of another worktree is taken for the current one, its difference is not compiled | new worktree, a body |
| changed classes of another module are not noticed | new worktree, a constant |
| a state made with other compiler options is taken | new worktree, a compiler option |
| a state made with another version of a processor is taken | new worktree, a processor for Java |
| the inputs of the taken state are not moved to the new folder, so a deleted file is not recognised | new worktree, a body |
| paths in KSP's own memory are not moved to the new folder | new worktree, the parent of a class for KSP |
| a damaged state is used | new worktree, the states are damaged |
| a state is put into a folder where another task keeps its files | new worktree, a folder shared with another task |
| files linked by a compiler plugin or by an annotation are not noticed | open-far-gone |

## Repeat it

- `mise run gradle:kotlin:measure -- --label after` measures. Linux x64 with cgroup v1, root and 16 GB.
- `mise run gradle:kotlin:verify -- --subject detekt --steps 30 --seed 1` compares with stock Gradle, `-- --bugs` plants the mistakes.
- `mise run gradle:kotlin:report` rebuilds this page, `-- --check` only compares it with the data.
