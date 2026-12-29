# Software Factory at Home on macOS

The macOS code has not run on a real Mac yet. The binary compiles and links, the shared part is tested on Linux, and what this page says about macOS itself comes from the sources of XNU, Libc, libmalloc, .NET 10 and Rust. `mise run check:machine` is there to confirm it.

## Checking on a Mac

You need .NET SDK 11.0.100, `git`, internet access and a finished build of Software Factory at Home: a release archive, or `artifacts/dist` after `mise run build`.

```
scripts/mise run check:machine -- artifacts/dist | tee ~/machine-check.txt
```

It took 197 seconds in one run, timed by hand on 27 December 2026 on a Linux x64 cloud machine with 4 cores. A watchdog stops the check after nine minutes, or when all its processes together reach 3.9 GB. `--quick` runs only the correctness checks and takes less than a minute. The program finds the SDK itself; `--dotnet` names another folder.

Everything the check writes lives in a temporary folder in `/tmp`: its own `SFAH_HOME`, its own `HOME`, its own NuGet packages. `sfah link` is never called, and your settings and the installed SDK are not changed. The folder is deleted at the end, also after Ctrl+C. If the terminal is killed, a `/tmp/sfah-check.*` folder may remain; it is safe to delete. The one thing outside is the check itself: `scripts/machine-check.cs` is compiled by `dotnet run`, which keeps the result in its usual cache.

The program prints in Russian, like the rest of the CLI: «прошло» is passed, «НЕ ПРОШЛО» is failed, «пропущено» is skipped. «внимание» is not a failure but something worth knowing. Then comes a table by kind of edit for two pinned solutions, GuardClauses and Quartz: seconds, average busy cores, footprint of the daemon and the worker, and on macOS the share of time on performance cores. The most useful lines to compare with Linux:

- «без правок» (no edits) and the time to walk the tree: the price of file system calls;
- «тело метода в листе» (method body in a leaf project): the most common edit an agent makes;
- «Простой» (idle): memory right after work and 45 seconds later, wakeups per second;
- the performance-core share of a daemon started through `taskpolicy -b`.

## Memory

The budget for workers is a quarter of the machine's memory, but at most half of what is available and at least 1 GB. On a 16 GB Mac with 5 GB available that is 2.5 GB. Memory under the file cache counts as available, because the system gives it up on request. `SFAH_MEMORY_MB` sets another budget.

After a full collection .NET returns heap regions at once. What `malloc` holds is returned by `malloc_zone_pressure_relief`, the counterpart of `malloc_trim` on Linux. The daemon learns about memory pressure from `kern.memorystatus_vm_pressure_level`.

## Cores and battery

`sfah machine` prints performance and efficiency cores separately, available memory and pressure. Given process ids, it also prints their footprint and, on macOS, their time on performance cores.

A process started from a terminal, an IDE or an agent gets the default class, and the system may put its threads on performance cores. Background mode is inherited, so the daemon clears it when it starts. A limit set by the parent cannot be cleared: `taskpolicy -c`, or `ProcessType` = `Background` in a launchd job. If checks are slow while performance cores are idle, run `sfah stop` and then `sfah check` from an ordinary terminal.

## Files

<!-- begin noedit -->
On Linux, a check of OrchardCore with no edits takes 413 ms (393–469, 5 runs) and makes 107 thousand system calls in the client, the daemon and the workers together; with a second worktree checked, 108 thousand. Measured with `mise run profile:noedit` on 2026-12-27: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64.
<!-- end noedit -->

FSEvents is not worth it for now. It would save walking folders and reading file times, which can be no more than the whole time above. In exchange a check would have to wait for events to arrive: until an edit is delivered, the answer would be green for the old files. This is worth another look if «без правок» on a large solution takes more than a second on a Mac.

Copies between the cache and a worktree on APFS are clones and take no extra space: `File.Copy` in .NET and `fs::copy` in Rust call `clonefile`. A clone is only possible within one volume, so on another volume, such as an external disk, the copy is a real one.

By default APFS ignores case and Unicode form in names but preserves both. When a name differs from a pattern only in that, the daemon asks MSBuild.

## Quarantine

An archive downloaded by a browser is marked with quarantine, and Finder passes the mark on to the unpacked files. Software Factory at Home is not notarized by Apple, so macOS refuses to run such a file. Files downloaded by `curl` carry no mark, so the installer that the skill runs needs neither notarization nor extra steps. If you did download the archive in a browser and trust the source, remove the mark from the folder:

```
xattr -dr com.apple.quarantine <unpacked folder>
```

A build made on the same Mac needs nothing: the linker signs it.

## The build engine

On a Mac `dotnet build` and `dotnet test` run MSBuild with the compiler of Software Factory at Home. The build engine is there too, but it has never run on a Mac, so it starts only when asked: `SFAH_BUILD=on`. The macOS job of CI runs its tests (`tests/dotnet_front.rs`) and reports the result without failing.

The engine may skip a build only when it knows every file the last one read. A library (`engine/trace`) records that. On macOS `DYLD_INSERT_LIBRARIES` loads it into every program. The `dotnet` that Microsoft signs allows this: the signature of the 10.0.0 runtime for Apple Silicon has the entitlements `allow-dyld-environment-variables` and `disable-library-validation`.

Programs of the system itself, such as `/bin/sh` and `/usr/bin/git`, never load such a library, and the programs they start do not either. Every start of a program is therefore recorded, and the library answers from inside it. A build with a start that got no answer is not remembered: the next one runs the targets again. So a project whose targets call `Exec` gets no shortcut on a Mac.

## Which dotnet

Software Factory at Home takes `dotnet` from `PATH`. Without it, it looks at `DOTNET_ROOT`, `/etc/dotnet/install_location`, `/usr/local/share/dotnet`, the Homebrew folders and `~/.dotnet`. There are workers only for SDK 10.0.404 and 11.0.100. Homebrew installs the latest version (11.0.101 on 25 December 2026); with it `sfah check` answers that there is no worker, and builds go through stock `csc`. `mise install` in the checkout of Software Factory at Home installs a supported SDK.
