# Gradle as a native executable

An experiment of Software Factory at Home: Gradle's client and daemon as one native executable, so that the first build on a machine starts at once. Plugins and build scripts are the same files as always and are loaded while the build runs. [The results](../../docs/native-gradle.md) are generated from measurements.

This is not an official Gradle and is not endorsed by Gradle, Inc. Gradle is a trademark of Gradle, Inc.

## Commands

They need Linux x64, 16 GB of memory and about 60 GB of disk (cgroup v1/v2 is used when running as root; otherwise process tagging tracks the daemon tree). The first run downloads the pinned sources and JDKs of `pins.json` and checks their sums.

| Command | What it does |
|---|---|
| `mise run gradle:native:build` | Builds GraalVM from the pinned fork with our patches, then Gradle, then the executable |
| `mise run gradle:native:build -- programs` | Builds an executable for every Java program that earlier builds started, above all the Kotlin compiler |
| `mise run gradle:native:options` | Verifies startup options (`-Xmx`/`-Xms`/`-Xmn`/`-Xss`, `-D`, `-XX`, fallback to JVM, GC monitor) |
| `mise run gradle:native:soak` | Runs 50+ builds with edits and periodic reconfigurations in a single daemon process |
| `mise run gradle:native:verify` | Compares every build step with stock Gradle on the projects of `verify.json` |
| `mise run gradle:native:measure`, `:hits`, `:split` | Measures builds, full cache hits, and whose time it is |
| `mise run gradle:native:report` | Writes the document again; with `-- --check` only compares it with the data |

## How it works

The executable contains the compiled code of the Gradle distribution and of the JDK. Which classes to compile is not a list written by hand: ordinary builds run on a JVM once and their loaded classes are recorded.

A plugin or a compiled build script is not in the executable. The virtual machine inside it reads the class file, interprets it, and compiles what runs often (two-tier JIT). No plugin is named anywhere in this folder.

When a build starts another Java program, the executable looks at the contents of its jars, its main class and its options. If a native version of exactly this program exists, that is started. Otherwise the JVM runs it as always and the classes it loads are recorded, so that `build -- programs` can make one. This is how several versions of the Kotlin compiler live side by side: one executable for each version, made on the user's machine or shipped.

Tests and compilers for other Java versions run on the user's JDK, as in stock Gradle. If the project asks for a daemon on another Java version than 25, or for a Java agent or debugger in the daemon or client, the unchanged Gradle (`bin/gradle-jvm`) in the same folder does the build.

## Gradle versions covered

This build covers Gradle 9.9.4 on JDK 25 only (pinned in `pins.json`). A Gradle wrapper dispatcher can match `distributionUrl` in `gradle-wrapper.properties` against installed native images by exact Gradle version and fall back to the stock distribution for any uncovered version, unsupported JDK, or agent/debug flag.

Supporting each additional Gradle version requires:

- Porting `patches/gradle/native.patch` (11 files, ~800 lines covering installation lookup, launcher/bootstrap, single-loader classloading, daemon starter/parameters, and GC monitoring) to that Gradle release.
- Running class training (`gradle:native:build -- classes`, ~10–15 min) and the native-image build (`gradle:native:build -- image`, ~20–25 min, ~780 MB binary per Gradle version).
- Running `gradle:native:options`, `gradle:native:soak`, and `gradle:native:verify` as the acceptance gate.

Kotlin compiler versions do not require porting patches: `Programs.java` keys compiler executables by main class, JVM flags, and jar central directories, so multiple Kotlin versions coexist alongside a single Gradle image.

## One image with a shared engine for many worktrees

Today, two concurrent builds in two worktrees start two native daemon processes (as stock Gradle does). Because the native executable maps its ahead-of-time code and read-only image heap from the same file, extra daemons share those read-only pages in RAM (counted once in PSS), unlike separate JVMs that each JIT-compile Gradle independently.

To avoid running one daemon per worktree altogether, the same native image can also hold a shared multi-worktree engine (such as the `gradle/engine/` branch, which is not in this checkout so the combination is untested here):

- One binary, multiple entrypoints: `NativeMain` already switches between `GradleMain` (client) and `GradleDaemon` (daemon) by the first argument. Adding the shared engine entrypoint (or hosting multi-worktree scheduling inside the daemon) keeps a single ~780 MB executable and shares all compiled Gradle and JDK code with zero duplicate image size.
- Bounded memory over long lifetimes: a shared engine serves dozens of builds across many worktrees in one process. Metaspace mark-and-sweep class unloading in SerialGC frees unloaded script/plugin classloaders and their runtime-loaded classes between reconfigurations, `RuntimeCodeArena` packs JIT-compiled methods into fixed-size arenas instead of per-method `mmap`s (staying well under Linux `vm.max_map_count`), and `GarbageCollectorMonitoringStrategy.SUBSTRATE_SERIAL` lets Gradle's own daemon health monitor observe the Substrate heap.
- Shared compilers and runtime plugins: unmodified project plugins keep loading at run time through RCL and two-tier JIT without naming plugins at build time, while compiler daemons (`kotlinc` via the Build Tools API or Kotlin daemon) either run as content-addressed native executables (`Programs.java`) per Kotlin version or live in-process when versions match.
- Engine responsibilities on the Java side: per-worktree working directory isolation, cross-worktree configuration-cache and task-state sharing, and concurrent request scheduling inside one daemon remain the job of the Java engine layer; the native image provides instant cold start, shared read-only code pages, and bounded long-lived execution.

## Who solves which difficulty

| Difficulty | Solved in | How |
|---|---|---|
| Class loaders that hide classes from each other | Gradle | Gradle's own classes live in one loader; plugins and scripts keep their loaders and the filters between them |
| Plugins that look at the system class loader | both | `LauncherClassLoader` exposes only the launcher jars (not all of Gradle), while `ServicesHook` registers boot-layer JDK modules (`jdk.compiler`) into its `ServicesCatalog` so `ToolProvider.getSystemJavaCompiler()` works without leaking Gradle jars |
| Plugins that read all system properties | Gradle | Properties of the executable are removed at start, missing standard ones are set |
| Startup options (`-Xmx`, `-XX`, `-D`, env vars) | both | `NativeMain` re-execs itself with `-X`/`-XX` from `JAVA_TOOL_OPTIONS`/`JAVA_OPTS`/`GRADLE_OPTS`/`_JAVA_OPTIONS`, applies `-D` in HotSpot precedence order, translates supported daemon flags, and falls back to `gradle-jvm` for agents, JDWP, or other JDKs |
| Memory growth and `max_map_count` over many builds | GraalVM & Gradle | Metaspace mark-and-sweep class unloading in SerialGC, `RuntimeCodeArena` packed JIT code arenas, and `SUBSTRATE_SERIAL` in `GarbageCollectorMonitoringStrategy` |
| Classes made while the build runs, Groovy, `invokedynamic` | GraalVM fork | Its run-time class loading with two-tier JIT; our patch finds overrides that only such classes call |
| Gradle's Java agent | Gradle | Its own second way, rewriting plugin bytecode before loading, is always used |
| Reflection | GraalVM | Queries that the executable has no data for are answered from class files |
| Configuration cache | nothing to do | Works once reflection on fields works |
| Native libraries | nothing to do | Loaded from Gradle's jars as always |
| Stack traces in messages | GraalVM | Frames are named as on the JVM, because Gradle finds the line of a script by them |
| Flight Recorder events in tools, as in KSP | GraalVM | Event classes that are loaded at run time are registered when asked for |
| Compiler daemons | the executable | Replaced by native programs with the same contents, see above |

## What a release has to include

- GraalVM is licensed under GPL version 2 with the Classpath Exception. The exception allows an executable under other terms, but the GraalVM code in it stays under the GPL: publish the source of the fork at the pinned commit, `patches/graal` and the build instructions, or a written offer for them, with the licence text and the exception.
- The JDK classes inside come from the Labs JDK build of OpenJDK, under the same licence, with its own third-party notices (`legal/` of the JDK).
- Gradle is under the Apache License 2.0: include its `LICENSE` and `NOTICE`, say which files were changed (`patches/gradle`), and include the notices of the libraries in its `lib` folder.
- A shipped executable of the Kotlin compiler needs the Apache-2.0 licence and notices of Kotlin and of the libraries in its jars. An executable made on the user's machine is not a distribution.
- The name must not suggest an official Gradle. Only an owner of the trademark can allow more than saying what the program is compatible with.

This is a summary by an engineer, not legal advice.

## Moving to a new version

For a new Gradle, change `pins.json`, apply `patches/gradle` and repair what does not apply; the patch touches how processes start, class loaders, daemon health monitoring, and the location of the installation. For a new GraalVM, the same with `patches/graal`; it touches run-time class loading, SerialGC/Metaspace unloading, JIT code arenas, reflection, Flight Recorder, certificates and stack traces, which change often. Then build and run `options`, `soak`, and `verify`: they are the acceptance test. Executables of the Kotlin compiler are made again for each Kotlin version without any patch.
