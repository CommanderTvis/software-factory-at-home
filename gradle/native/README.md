# Gradle as a native executable

The engine of `sfah gradle` as one native executable, client and daemon, compiled ahead of time with GraalVM. Plugins and build scripts are the same files as always and are loaded while the build runs. An installation with `bin/gradle-native` uses it for every build it can run; the JVM is the fallback, and each start of a JVM is written with its reason to `jvm.log` in the daemon folder. [The results](../../docs/native-gradle.md) are generated from measurements.

This is not an official Gradle and is not endorsed by Gradle, Inc. Gradle is a trademark of Gradle, Inc.

## Commands

They need Linux x64, 16 GB of memory and about 60 GB of disk (cgroup v1/v2 is used when running as root; otherwise process tagging tracks the daemon tree). The first run downloads the pinned sources and JDKs of `pins.json` and checks their sums.

| Command | What it does |
|---|---|
| `mise run gradle:native:build` | Builds GraalVM from the pinned fork with our patches, then the engine, then the executable. The steps `graal`, `install` and `image` also run one by one; `SFAH_GRADLE_VERSION` chooses the Gradle version of the last two |
| `mise run gradle:native:build -- image --quick --symbols` | A faster build with less optimised code, and names of functions for perf, gdb and heap dumps |
| `mise run gradle:native:build -- classes` | Records `classes.txt` again: the classes that ordinary builds load on a JVM |
| `mise run gradle:native:build -- pack` | Makes the archive for a release, with its licences, and a `.pin` beside it. `mise run release -- --images <folder> --images-url <address>` puts both into a release. `sfah` uses an image only with the jars it was built from. `unpack <archive>` makes an installation of it for the tests |
| `mise run gradle:native:build -- programs` | Builds an executable for every Java program that earlier builds started, above all the Kotlin compiler |
| `mise run gradle:native:build -- check` | Tests which class paths a program accepts; `--image` also builds and runs an example |
| `SFAH_GRADLE_ENGINE=<installation> mise run gradle:test`, `gradle:verify` | The tests of the engine and the comparison with stock, on the executable |
| `mise run gradle:native:options` | Verifies startup options (`-Xmx`/`-Xms`/`-Xmn`/`-Xss`, `-D`, `-XX`, fallback to JVM, GC monitor) |
| `mise run gradle:native:soak` | Runs 50+ builds with edits and periodic reconfigurations in a single daemon process |
| `mise run gradle:native:verify` | Compares every build step with stock Gradle on the projects of `verify.json` |
| `mise run gradle:native:measure`, `:hits`, `:split` | Measures builds, full cache hits, and whose time it is |
| `mise run gradle:native:profile` | CPU and wall time of the image: bytecode from outside it that is interpreted, its JIT, the code from the JIT, ahead-of-time code and other processes, by jar. Needs an image built with `--symbols`, root and perf; the image samples itself when `SFAH_NATIVE_PROFILE` names a folder |
| `mise run gradle:native:report` | Writes the document again; with `-- --check` only compares it with the data |

## How it works

The executable contains the compiled code of the Gradle distribution and of the JDK. `classes.txt` says which classes to compile. It is not written by hand: ordinary builds run on a JVM once and their loaded classes are recorded. Names that a Gradle version does not have are skipped, so one list serves all versions.

A plugin or a compiled build script is not in the executable. The virtual machine inside it reads the class file, interprets it, and compiles what runs often (two-tier JIT). No plugin is named anywhere in this folder.

When a build starts another Java program, the executable looks at its main class, its options and the contents of its jars. If a native program that is right for them exists, that is started. Otherwise the JVM runs it as always and the classes it loads are recorded, so that `build -- programs` can make one. Each start on the JVM adds the main class to `programs.log` in the daemon folder, and `gradle:verify` prints how many there were.

### One program for a compiler, any versions of the libraries around it

Two projects with the same Kotlin compiler rarely have the same class path: `kotlin-reflect` and the coroutines have the version that the project chose. So the executable contains only the core: the jar with the main class and the jars that a large part of it uses. For Kotlin these are the compiler, `kotlin-stdlib` and the daemon. `java/prepare/Outside.java` decides it by counting classes; no library is named there. Everything else comes from the class path of the run.

- A method of the core that names a class outside it is compiled as a call of `ClassFileBody`. Its real body is read from the jar at run time, then interpreted and compiled by the JIT. This includes classes that no recorded class path had, because another one may have them.
- A class whose parent or initializer needs something outside the core is not in the executable. It is loaded from its jar like a plugin.
- `Signatures.java` keeps the real names in signatures and field types with outside classes. The image builder alone would write `Object` there, and the bodies from the jars would not find these methods.

`java/feature/Parts.java` chooses the program at run time. The jars of the core must have the same contents and order, and the options must be the same. It refuses a program if another jar before the core has one of its classes, or if a jar adds others through `Class-Path`. A refusal means the JVM, and it is counted in `programs.log`.

Compiler plugins (serialization, all-open, no-arg, Compose, scripting) are not in the executable. The daemon loads them in class loaders of their own, and they are interpreted and compiled by the JIT, so one program serves every plugin. They, `kotlin-reflect` and the coroutines start slower than the compiler itself. kapt runs in a process of Gradle, not in this program.

`mise run gradle:native:build -- check` tests the choice on a small example in seconds, without GraalVM. With `--image` it also builds the example and compares its output with the JVM for another version of a library, an added library and a changed order.

What is not covered:

- Every compiler version needs its own build, and so does another set of JVM options other than memory and system properties.
- A program is only made for a compiler that a build on this machine started before. Its recorded classes decide what is compiled; the rest is interpreted, which is slower but not wrong.
- Programs are not shipped yet. `results/sizes.tsv` has the size and build time of each one built; a build needs about 12 GB of memory. The archive could be delivered like the image of Gradle: one file for each compiler version, downloaded when a build first starts that compiler. The compiler of Gradle itself (its version compiles `buildSrc` and precompiled scripts) should come first, then the latest patch version of each Kotlin line in use.

Tests and compilers for other Java versions run on the user's JDK, as in stock Gradle. If the project asks for a daemon on another Java version than 25, or for a Java agent or debugger in the daemon or client, the engine on the JVM (`bin/gradle`) in the same folder does the build.

The patches to Gradle are those of the engine, in `../engine/patches`; there is no second set. The workflow `gradle-native.yml` builds the executable, runs the tests of the engine on it and compares it with stock Gradle.

## Gradle versions covered

Built and tested: 9.9.4 and 9.1.0. The patches of 9.2 to 9.8 contain the same changes and compile; the workflow also builds 9.2.1 and 9.3.1. The executable contains Java 25, and Gradle runs on Java 25 only from 9.1 on, so 8.13 to 9.0 run on the JVM. So does a build that wants its daemon on another Java version. The Kotlin compiler needs no patches for a new version.

## Who solves which difficulty

| Difficulty | Solved in | How |
|---|---|---|
| Class loaders that hide classes from each other | Gradle | Gradle's own classes live in one loader; plugins and scripts keep their loaders and the filters between them |
| Plugins that look at the system class loader | both | `LauncherClassLoader` exposes only the launcher jars (not all of Gradle), while `ServicesHook` registers boot-layer JDK modules (`jdk.compiler`) into its `ServicesCatalog` so `ToolProvider.getSystemJavaCompiler()` works without leaking Gradle jars |
| Plugins that read all system properties | Gradle | Properties of the executable are removed at start, missing standard ones are set |
| Startup options (`-Xmx`, `-XX`, `-D`, env vars) | both | `NativeMain` re-execs itself with `-X`/`-XX` from `JAVA_TOOL_OPTIONS`/`JAVA_OPTS`/`GRADLE_OPTS`/`_JAVA_OPTIONS`, applies `-D` in HotSpot precedence order, translates supported daemon flags, and falls back to the JVM for agents, JDWP, or other JDKs |
| Memory growth and `max_map_count` over many builds | GraalVM & Gradle | Metaspace mark-and-sweep class unloading in SerialGC, `RuntimeCodeArena` packed JIT code arenas, and `SUBSTRATE_SERIAL` in `GarbageCollectorMonitoringStrategy` |
| Classes made while the build runs, Groovy, `invokedynamic` | GraalVM fork | Its run-time class loading with two-tier JIT; our patch finds overrides that only such classes call |
| Gradle's Java agent | Gradle | Its own second way, rewriting plugin bytecode before loading, is always used |
| Reflection | GraalVM | Queries that the executable has no data for are answered from class files |
| Configuration cache | nothing to do | Works once reflection on fields works |
| Native libraries | nothing to do | Loaded from Gradle's jars as always |
| Stack traces in messages | GraalVM | Frames are named as on the JVM, because Gradle finds the line of a script by them |
| Flight Recorder events in tools, as in KSP | GraalVM | Event classes that are loaded at run time are registered when asked for |
| Compiler daemons | the executable | Replaced by native programs with the same core, see above |
| Kotlin compiled in Gradle's own process (`kotlin.compiler.execution.strategy=in-process`) | the engine | There the compiler would be interpreted, so the executable sends such tasks to the Kotlin daemon, a program of its own; the compiler and its options stay the same. If the daemon does not start, the task compiles where the project asked |

## How it reaches a user

The image is a file of its own beside the release, about 300 MB, and not part of the program's archive. The Linux x64 archive has only a pin for each version, `libexec/sfah/gradle/<version>/native.pin`: address, size and SHA-256. The first build with such a Gradle version runs on the JVM and starts the download in the background. When the checksum is right, the image is unpacked into `~/.sfah/gradle-native`, and the next build uses it. An older image of the same version is deleted then.

Without a network, with a wrong checksum or without `curl`, builds stay on the JVM; after a failure `sfah` tries again an hour later, and `~/.sfah/gradle-native/log` says what happened. `--offline` starts no download. `SFAH_GRADLE_NATIVE=off` switches the image off. `sfah uninstall` removes it.

The nightly release builds the images first. If one cannot be built, or was built from other jars than the release has, the release appears without it.

## What a release has to include

`pack` puts the licences, the patches of GraalVM and the notices of Gradle's libraries into the folder `licenses` of the archive.


- GraalVM is licensed under GPL version 2 with the Classpath Exception. The exception allows an executable under other terms, but the GraalVM code in it stays under the GPL: publish the source of the fork at the pinned commit, `patches/graal` and the build instructions, or a written offer for them, with the licence text and the exception.
- The JDK classes inside come from the Labs JDK build of OpenJDK, under the same licence, with its own third-party notices (`legal/` of the JDK).
- Gradle is under the Apache License 2.0: include its `LICENSE` and `NOTICE`, say which files were changed (`../engine/patches/gradle`), and include the notices of the libraries in its `lib` folder.
- A shipped executable of the Kotlin compiler needs the Apache-2.0 licence and notices of Kotlin and of the libraries in its jars. An executable made on the user's machine is not a distribution.
- The name must not suggest an official Gradle. Only an owner of the trademark can allow more than saying what the program is compatible with.

This is a summary by an engineer, not legal advice.

## Moving to a new version

A new Gradle needs a patch of the engine first. For a new GraalVM, change `pins.json`, apply `patches/graal` and repair what does not apply; it touches run-time class loading, SerialGC/Metaspace unloading, JIT code arenas, reflection, Flight Recorder, certificates and stack traces, which change often. Then build and run `options`, `soak`, and `verify`: they are the acceptance test. Executables of the Kotlin compiler are made again for each Kotlin version without any patch.
