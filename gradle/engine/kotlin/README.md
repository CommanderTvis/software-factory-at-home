# Kotlin tasks start from another worktree's state

Part of the patched Gradle behind `sfah gradle`. Results: [docs/gradle-kotlin.md](../../../docs/gradle-kotlin.md).

Gradle runs a Kotlin task incrementally only when the same folder already holds its previous outputs. A new worktree has none, and an exact answer in the cache does not help once a line has changed. `BaseStep` closes that gap: when nobody has the exact answer, it looks for the nearest state of the same task, puts its outputs in place and tells Gradle that this is what the task produced last time. Gradle then compares the inputs itself and hands the differences to the project's own plugin. To the plugin it looks like a build that came from the cache and was then edited. No class of a plugin is changed.

## Which state fits

Two runs belong together when the task, its implementation, every option, every input that is not incremental (compiler, compiler plugins, processors) and the names of the outputs are equal. Among those the state with the fewest different files wins. A state of the worktree itself is preferred when it exists.

A state holds the outputs, the fingerprints of the incremental inputs with paths relative to the worktree, and for KSP its own memory in `build/kspCaches`. It lies in the engine's store, under the same limit and the same cleaning.

## Which tasks

| Task | What happens |
|---|---|
| `KotlinCompile`: JVM, Android variants, the JVM target of a multiplatform project | from a state |
| `KaptGenerateStubsTask` | from a state |
| `KspAATask` | from a state together with KSP's own memory |
| `JavaCompile` | from a state |
| kapt itself | whole in a new worktree. It reads unchanged classes from a folder that the next task fills, so another worktree's memory could give a wrong answer |
| JS, Wasm, Native and everything else | whole, as in stock Gradle |

The journal `incremental.tsv` in the store's folder has a line for each task: `base`, `own`, `whole` or `refused`, and the reason.

## Links the compiler does not see

Incremental Kotlin compilation has known wrong answers. In a new worktree stock Gradle compiles the whole module and is right, so a taken state must not bring those answers in. `Links` compares an outline of every Kotlin file (its words without the bodies of functions, its annotations, the classes it makes) and refuses the state when

- two files declare one class of the JVM, for example a class named like the facade of a file;
- a declaration or another module has changed and the module has a compiler plugin that may look from one file into another: Compose, Metro and every plugin not known to be safe;
- an annotation class has changed and all-open, no-arg, serialization or a similar plugin looks at annotations;
- annotations have changed and the compiler is older than Kotlin 2.4, which does not follow them.

A changed body passes all of these. A plugin is recognised as the compiler does it, by the service file in its jar. In a worktree that already has its own state nothing changes: it behaves as stock does after an edit.

The Compose plugin reads `stabilityConfigurationFiles` but does not declare them as an input of the task. After an edit of such a file alone, stock Gradle says `UP-TO-DATE` in a worktree that is already built and takes old classes from its build cache in a new one. The engine does the same, and it does so in a new worktree also when the project has no build cache, where stock would compile. The step `compose-file` of the check shows this as a difference from a clean build. `--rerun-tasks` gives the new classes in both.

Warnings follow stock too: a file that was not compiled again repeats none.

## Paths inside

Kotlin's own caches are relative. The rest is rewritten exactly and only when the reverse change gives the same bytes: Java-serialized files of KSP, its table of looked-up files, and the `.kapt_metadata` files next to stubs. After that every byte, also inside compressed pages of a map, is searched for the path of the worktree. If it is found, the state is not stored and the task runs whole.

An option that names a folder of the worktree also refuses: it may point to an output that the task does not declare.

## What other targets would need

JS and Wasm: `Kotlin2JsCompile` keeps the same kind of caches and would fit the same step; its link task and its caches need a check of their own. Native: the compile task to a klib is not incremental, and the cache of the linker is per project; both would need work inside the compiler.

## Files

`BaseStep`, `Bases`, `LocalState`, `Lookups`, `MapValues`, `JavaStream`, `KaptMetadata`, `Links`, `Outline` in `gradle/engine/java`. `lib/Edits.cs` makes the edits for the check, `bugs.json` has the planted mistakes, `sample` is the project for the fixed part of the check. `plugins` (Kotlin 2.5.0, nine compiler plugins) and `older` (Kotlin 2.3.21) come with lists of edits on which incremental compilation is known to go wrong.
