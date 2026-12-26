# Kotlin with many worktrees: what can be reused?

A new worktree with one changed line can be checked in 0.71 s to 1.4 s instead of 5.6 s to 24 s, 7.9x to 17x faster than Gradle with its best settings. That is a prototype, but it needs no changes to the Kotlin compiler. For a project with large modules, existing tools can win back much of the time if a new worktree is built once before the first edit.

One case got worse: when an edit breaks other files of a large module, the prototype needs 11 s where Gradle needs 1.9 s. The reason and the choice it leaves are explained below.

The question measured here is "does it compile": the errors and warnings an agent needs after an edit. Tests and packaging are left out. Thirty agents in thirty git worktrees of one repository ask it all day, and their worktrees are almost identical.

## What users pay today

Two open-source Kotlin/JVM projects at pinned commits, both on Kotlin 2.5: a Spring service that is one large module (80,000 lines without tests) and detekt, which compiles 34 modules (44,000 lines in the repository without tests). Gradle runs with its best working settings: a build cache shared by all worktrees, the configuration cache, and parallel modules. Time, then peak memory of all processes together:

|  | Service, Gradle | Service, prototype | detekt, Gradle | detekt, prototype |
|---|---|---|---|---|
| First worktree, from zero | 53 s, 3.0 GB | 56 s, 1.5 GB | 69 s, 4.7 GB | 69 s, 2.6 GB |
| New worktree, one line changed | 25 s, 3.5 GB | 1.4 s, 1.7 GB | 5.6 s, 4.8 GB | 0.71 s, 1.8 GB |
| Next edit inside a function | 3.4 s, 3.6 GB | 0.91 s, 1.8 GB | 1.7 s, 4.9 GB | 0.53 s, 1.8 GB |
| Edit of a function signature | 2.5 s, 3.7 GB | 1.5 s, 1.8 GB | 3.5 s, 4.9 GB | 1.7 s, 1.9 GB |
| Edit with an error in the same file | 1.3 s, 3.7 GB | 0.63 s, 1.6 GB | 1.3 s, 4.9 GB | 0.34 s, 1.9 GB |
| Edit that breaks other files | 1.9 s, 3.7 GB | 11 s, 1.9 GB | 1.6 s, 5.0 GB | 1.1 s, 1.9 GB |
| Two agents at once, each in a new worktree | 35 s, 5.1 GB | 1.1 s, 1.7 GB | 19 s, 5.9 GB | 0.53 s, 1.9 GB |

The table shows medians of 5 runs on 4 cores with a 14 GB limit. Memory shared between processes is counted once: it is the sum of PSS. [Every row and every setup](../kotlin/results.md), [how to repeat it](../kotlin/README.md).

In the service's new worktree the time goes to the compiler: 2.0 s before the first task, then 12 s of analysis and 7.7 s of code generation, because one changed line makes Gradle compile the whole module. In detekt Gradle takes all modules but one from the cache, so the loss is smaller. After that Gradle is quick: of the 3.4 s for the service's next edit, analysis and code generation take 0.31 s.

## Which guesses were true

- Incremental state belongs to one worktree: true in practice. The compiler can already move its state between folders, and Gradle's build cache stores it. But Gradle takes it from the cache only when nothing in the module differs.
- Every parallel build brings its own daemons: half true. Two builds at once start two Gradle daemons but share the Kotlin daemons, 1 for the service and 3 for detekt.
- An agent that only wants errors pays for code generation: true but unimportant. After an edit only a few files go through it, and some errors, such as two functions with the same JVM signature, are found only there. The prototype therefore keeps it.

## Where the existing setups stop helping

- The shared build cache works between worktrees at different paths, but its unit is a module. One changed line is a miss.
- The configuration cache belongs to one folder: a new worktree configures the build again.
- Compile avoidance works between worktrees too. This is why detekt loses less than the service.
- The compiler inside the Gradle process saves memory for one agent (2.3 GB against 3.5 GB), but two agents no longer share a warm compiler: 61 s against 35 s.
- Isolated projects gave the service nothing and does not work with detekt's build scripts.
- Copying `build` and `.gradle` into the new worktree does not help: Gradle's history is tied to the path, and it compiles the module again. This was tried by hand, not measured.
- An incremental Gradle build prints warnings only for the files it recompiled: 9 of the service's 648.

## The free improvement

If the base commit is in the shared build cache, building the new worktree before the first edit takes 2.4 s for the service and 4.2 s for detekt. Gradle then has the compiler's state in place, and the first edit takes 3.1 s and 1.5 s. Together that is 5.5 s instead of 25 s for the service. For detekt the sum does not change, 5.7 s against 5.6 s, but the first part can be done before the agent starts waiting. Whatever creates worktrees for agents can do this today, without any new code of ours. It stops working when the base commit was never built or the agent edits first.

Against that recipe the prototype is 4.0x to 8.0x faster in a new worktree. Its larger advantage is with several agents: two at once peak at 1.7 GB against 5.1 GB for the service and 1.9 GB against 5.9 GB for detekt, because Gradle needs a process of its own for each parallel build.

## How the prototype works

One long-living process hosts the compiler for all worktrees. It asks Gradle once how each module is compiled and remembers the answer until a build file changes. For each module it keeps the compiled classes and the compiler's incremental state, stored by content. A new worktree starts from the nearest state, whichever worktree made it: the process copies that state and lets the compiler's own incremental mode compile the difference.

| Reused between worktrees | Not reused |
|---|---|
| The compiler process: warm code, open library files, compiler plugins | The answer from Gradle, when something the build scripts read changes |
| Compiled classes and incremental state of every module | Which files the compiler has open: a restarted process starts with cold code |
| Answers for modules with the same content, including errors | A module whose edit breaks other files: the full list of errors needs a full compile |
| Warnings of files that were not recompiled | Parsed and analysed sources in memory: the compiler has no public way to share them |

Asking Gradle is slow: it took 9.2 s for the service and 36 s for detekt. When this was measured, it asked again after a change to any file that is not a source, even a README. Now it takes the inputs of the build scripts from the report of Gradle's configuration cache and asks again only when one of them changes, or when a file appears or disappears.

An edit that breaks other files is the one measured case where the prototype can be slower than Gradle: 11 s against 1.9 s in the service. The incremental compiler stops at the first round with errors and may not have seen the rest. Gradle stops there too. The prototype compiles the module whole, so its list is the same as a clean build's. `sfah check` now gives the first errors at once and says so when the list may be incomplete; `--limit 0` gives the full one. In small modules this costs little: 1.1 s in detekt.

## Is the answer the same as the stock compiler's?

Yes in every comparison made. A checker edits three worktrees in turn and after each step compares the exit code and all errors and warnings with a clean Gradle build. The edits cover function bodies, signatures, new, deleted and moved files, dependencies and compiler options.

| Project | Steps compared | Of them compile | Refused | Differences |
|---|---|---|---|---|
| Sample, three modules | 200 | 83 | 0 | 0 |
| Spring service | 14 | 8 | 0 | 0 |
| detekt | 14 | 8 | 0 | 0 |

To test the checker itself, 8 bugs were planted in the cache one at a time. It found all of them: compiler options left out of the key, at step 2; changes in other modules left out of the key, at step 11; old warnings kept for a recompiled file, at step 3; errors of a partial compilation trusted, at step 5; a library replaced under the same name, at step 200; a file the build scripts read left out, at step 2; damaged states on disk used, at step 8; the first errors called the full list, at step 5. The replaced library showed itself as a compiler crash, not as a wrong answer. Some steps return to an earlier content, so the steps are not all different.

This does not prove that no difference exists. The compiler's incremental mode is the same code Gradle users rely on, and any bug in it would reach us too.

## What the prototype refuses or does not see

- Modules where Java and Kotlin are compiled together, and modules with KSP or kapt. Those need Java compilation or a source generator first, and Gradle has to answer. Sources generated only from build files, as in detekt, work.
- Compiler options that point at a file inside the worktree, and library files stored inside the repository.
- Android and Multiplatform, which were not studied. Android adds resource classes, a variant for each build type, and usually KSP. Multiplatform compiles shared source sets for several targets, and only the JVM part has this kind of incremental state.
- Sources generated by the build are taken from the first worktree. If a generator writes the worktree's own path into them, the prototype does not notice.
- Dependencies that change without a change in any file, such as snapshot versions, are noticed only when the plan is asked for again.
- A build whose scripts start other programs or read something Gradle does not name: the plan is asked for again after any change to a file that is not a source.

The prototype only answers the question. It does not put classes into the worktree's `build` folder, so running tests still needs Gradle.

## What a real product takes

The worker is now part of Software Factory at Home: the daemon starts it, `sfah check` recognises a Gradle build and runs Gradle when the worker refuses, and states survive a restart. How this works is in [architecture.md](architecture.md). What is left, roughly in this order:

- Java next to Kotlin, then KSP. Many real projects need these, so without them the product covers few users.
- The plan depends on internal members of the Kotlin Gradle plugin. Each plugin version needs a test, or JetBrains has to offer a public way.
- Full builds: a Gradle plugin that takes classes from the worker, so that tests start sooner.

As a rough estimate, not a measurement: Java and KSP are months of work for one developer.

## Upstream

Checked in the sources of Kotlin 2.5.0 and in the main branch as of December 24, 2026. The public Build Tools API already offers what the prototype uses: a compiler session that stays open, incremental state that can be moved, and compilation without Gradle. Nothing was found there that starts a changed module from another worktree's state. The natural place for it is the Kotlin Gradle plugin: on a cache miss it could take the nearest cached state instead of compiling from zero.

## Decisions for the architect

- Is it enough to build each new worktree once before handing it to an agent? This costs almost nothing and helps projects with large modules. It does not help with memory or with several agents at once.
- If not, should Java and KSP support come before anything else? The measured projects need neither, which flatters the prototype.
- Should the idea be proposed to JetBrains for the Gradle plugin? Nothing has been posted.
