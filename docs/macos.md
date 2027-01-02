# Software Factory at Home on macOS

Releases, `packaging/install.sh`, the Homebrew formula and the Nix package target Apple Silicon only (`macos-arm64`; `install.sh` checks `hw.optional.arm64` and refuses Intel Macs). In CI (`ci.yml`), `macos-15` builds and verifies the NativeAOT C# worker (`sfah-worker-native`) and build engine (`engine/<SDK>/MSBuild`), runs the test suites, builds the release archives and tests `install.sh` and the Homebrew formula. Performance on a developer MacBook — efficiency and performance cores under real load, idle wakeups, and bundle signing in [publish/README.md](../publish/README.md) — has not been measured and committed yet (only the separate-object NativeAOT prototype in [ilc/mac-report.md](../ilc/mac-report.md) was timed on an Apple M4 Pro). `mise run check:machine` is there to check and measure Software Factory at Home on a real Mac.

## Checking on a Mac

You need .NET SDK 11.0.100, `git`, internet access and a finished build of Software Factory at Home: a release archive, or `artifacts/dist` after `mise run build`.

```
scripts/mise run check:machine -- artifacts/dist | tee ~/machine-check.txt
```

It took 197 seconds in one run, timed by hand on 27 December 2026 on a Linux x64 cloud machine with 4 cores. A watchdog stops the check after nine minutes, or when all its processes together reach 3.9 GB. `--quick` runs only the correctness checks and takes less than a minute. The program finds the SDK itself; `--dotnet` names another folder.

Everything the check writes lives in a temporary folder in `/tmp`: its own `SFAH_HOME`, its own `HOME`, its own NuGet packages. `sfah link` is never called, and your settings and the installed SDK are not changed. The folder is deleted at the end, also after Ctrl+C. If the terminal is killed, a `/tmp/sfah-check.*` folder may remain; it is safe to delete. The one thing outside is the check itself: `scripts/machine-check.cs` is compiled by `dotnet run`, which keeps the result in its usual cache.

`scripts/machine-check.cs` prints in Russian (whereas the `sfah` CLI itself prints in English): «прошло» is passed, «НЕ ПРОШЛО» is failed, «пропущено» is skipped. «внимание» is not a failure but something worth knowing. Then comes a table by kind of edit for two pinned solutions, GuardClauses and Quartz: seconds, average busy cores, footprint of the daemon and the worker, and on macOS the share of time on performance cores. The most useful lines to compare with Linux:

- «без правок» (no edits) and the time to walk the tree: the price of file system calls;
- «тело метода в листе» (method body in a leaf project): the most common edit an agent makes;
- «Простой» (idle): memory right after work and 45 seconds later, wakeups per second;
- the performance-core share of a daemon started through `taskpolicy -b`.

## Native code and memory

On Apple Silicon (`macos-arm64`), the C# worker and the MSBuild engine host are NativeAOT executables signed by the linker, falling back to a `.NET` runtime helper when a project uses analyzers, generators or tasks outside the SDK ([architecture.md](architecture.md)). Building from source on an Intel Mac produces the `.NET` runtime worker only.

The budget for workers is a quarter of the machine's memory, but at most half of what is available and at least 1 GB. On a 16 GB Mac with 5 GB available that is 2.5 GB. Memory under the file cache counts as available, because the system gives it up on request. `SFAH_MEMORY_MB` sets another budget.

After a full collection .NET returns heap regions at once. What `malloc` holds is returned by `malloc_zone_pressure_relief`, the counterpart of `malloc_trim` on Linux. The daemon learns about memory pressure from `kern.memorystatus_vm_pressure_level`.

## Cores and battery

The hidden subcommand `sfah machine` (used by `scripts/machine-check.cs`) prints performance and efficiency cores separately, total and available memory, and memory pressure as `key=value` lines. Given process ids, it also prints their footprint, peak footprint, CPU time, wakeups and, on Apple Silicon, time on performance cores (`fast_ms`).

A process started from a terminal, an IDE or an agent gets the default class, and the system may put its threads on performance cores. Background mode is inherited, so the daemon clears it when it starts (`setpriority`). A limit set by the parent cannot be cleared: `taskpolicy -c`, or `ProcessType` = `Background` in a launchd job. If checks are slow while performance cores are idle, run `sfah stop` and then `sfah check` from an ordinary terminal.

## Files

<!-- begin noedit -->
On Linux, a check of OrchardCore with no edits takes 413 ms (393–469, 5 runs) and makes 107 thousand system calls in the client, the daemon and the workers together; with a second worktree checked, 108 thousand. Measured with `mise run profile:noedit` on 2026-12-27: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64.
<!-- end noedit -->

FSEvents is not worth it for now. It would save walking folders and reading file times, which can be no more than the whole time above. In exchange a check would have to wait for events to arrive: until an edit is delivered, the answer would be green for the old files. This is worth another look if «без правок» on a large solution takes more than a second on a Mac.

Copies between the cache (including the `publish` store and `sfah keep`) and a worktree on APFS are clones and take no extra space: `File.Copy` in .NET and `fs::copy` in Rust call `clonefile`. A clone is only possible within one volume, so on another volume, such as an external disk, the copy is a real one. File change checks in the worker compare size, write time, change time (`ctime`) and inode, as on Linux.

By default APFS ignores case and Unicode form in names but preserves both. When a name differs from a pattern only in that, the daemon asks MSBuild.

## Quarantine

An archive downloaded by a browser is marked with quarantine, and Finder passes the mark on to the unpacked files. Software Factory at Home is not notarized by Apple, so macOS refuses to run such a file. Files downloaded by `curl` carry no mark, so the installer that the skill runs needs neither notarization nor extra steps. If you did download the archive in a browser and trust the source, remove the mark from the folder:

```
xattr -dr com.apple.quarantine <unpacked folder>
```

A build made on the same Mac needs nothing: the linker signs it.

## The `dotnet` stand-in, the build engine and Gradle

Under `~/.sfah/front` (`sfah front`), `dotnet build` and `dotnet test` inside a git repository run on the build engine and `dotnet restore` on the restore engine, as on Linux (`src/dotnet.rs`), while `dotnet publish -o` reuses finished outputs from the publish store ([publish.md](publish.md)). `SFAH_BUILD=off` turns both engines off. The `macos-15` CI job runs the build-engine tests (`tests/dotnet_front.rs`). The `engine-macos` job compares the native build engine byte for byte with a clean stock `dotnet build` on Dapper (SDK 10.0.404), SSW.CleanArchitecture (SDK 11.0.100) and the Avalonia app WalletWasabi (SDK 11.0.100), including a rebuild after an edit and a build in a new worktree (`mise run engine:proof -- repositories --strict`).

The build engine may skip target execution only when it knows every file the last build read. A shared library (`libsfah_trace.dylib`, built from `engine/trace` for both `arm64` and `x86_64` via `lipo` so x64 tools under Rosetta such as `protoc` from `Grpc.Tools` load it) records file and network calls through `DYLD_INSERT_LIBRARIES`. The `dotnet` that Microsoft signs allows this: the Apple Silicon `.NET` 10 runtime carries the entitlements `allow-dyld-environment-variables` and `disable-library-validation`.

System binaries under `/bin/`, `/sbin/`, `/usr/` (outside `/usr/local/`) and `/System/`, scripts with `#!` pointing to them, and setuid or setgid binaries never load `DYLD_INSERT_LIBRARIES`, and neither do the processes they start. The tracer removes the variable before it starts them, so builds also work on a Mac with System Integrity Protection turned off, where these arm64e binaries would otherwise refuse to start. Every process launch is recorded, and `libsfah_trace.dylib` writes an acknowledgement when loaded. A build with an unacknowledged start keeps an opaque record. That record never answers a build alone and its outputs are not copied to other worktrees, so targets that call `Exec` (via `/bin/sh` or `/usr/bin/git`) run MSBuild again every time. It still serves as the earlier build, so unchanged projects are not recompiled and up-to-date targets are skipped, as in a stock incremental build. Clock queries are not intercepted on macOS either (`IS_CLOCK_UNSEEN = true` in `engine/trace/src/macos.rs`).

`sfah gradle` (and `./gradlew` or `gradle` through `~/.sfah/front` when `JAVA_HOME` is empty) runs the shared Gradle engine on the JVM for all versions in [gradle/engine/patches/gradle/versions.json](../gradle/engine/patches/gradle/versions.json). Native Gradle images are built for Linux x64 only, so macOS never downloads them.

## Which dotnet

Software Factory at Home takes `dotnet` from `PATH` (skipping `~/.sfah/front/dotnet`). When an app started from the Dock gives its agents a minimal `PATH` without `dotnet`, it looks in order at `DOTNET_ROOT`, `/etc/dotnet/install_location_arm64` (or `install_location_x64`), `/etc/dotnet/install_location`, `/usr/local/share/dotnet`, `/opt/homebrew/bin`, `/usr/local/bin`, `~/.dotnet`, `/usr/share/dotnet` and `/usr/lib/dotnet` (`src/csharp.rs`). There are C# workers only for SDK `10.0.404` and `11.0.100`. Homebrew installs the latest version (`11.0.101` on 25 December 2026); with it `sfah check` answers that there is no worker, and builds go through stock `csc`. `mise install` in the checkout of Software Factory at Home installs the supported SDKs.
