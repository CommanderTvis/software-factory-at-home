# Separate object files on macOS

The [separate mode](../objects/README.md) for `osx-arm64`: every assembly has its own object file, and an edit compiles only what it reaches. Results and limits are in [report.md](../mac-report.md). This page explains what differs from Linux and why.

It was developed on Linux: programs built with `ld64.lld`, compared with their object files by an independent checker and run under QEMU through a loader. `mise run ilc:mac-check` does the same on a Mac with Apple's tools, and has passed there.

## Use

```
dotnet publish -r osx-arm64 -p:CustomAfterDirectoryBuildProps=<repository>/ilc/mac/Separate.props
```

`mise run ilc:build` builds the compiler for the system it runs on. The linker is the `clang` that a normal NativeAOT publish uses; `-p:LinkerFlavor=lld` picks `ld64.lld` if it is installed.

## Object files

| ELF on Linux | Mach-O here |
|---|---|
| COMDAT groups: the linker keeps one copy of a type or method | Weak definitions. The file says `.subsections_via_symbols`, so each symbol starts a piece that is kept or dropped alone |
| Exception tables in the group of their method | Exception data is a piece of its own; `__compact_unwind` has one 32-byte record per method, and `__eh_frame` a DWARF record where compact unwind cannot describe the frame |
| `__start_` and `__stop_` symbols | `section$start$…` and `section$end$…` |
| Relocations with the added number inside | A separate record (`ADDEND`) before the relocation; a difference of two symbols is a pair (`SUBTRACTOR`, `UNSIGNED`) |
| One 32-bit distance per access | `ADRP` for the 4 KB page and 12 bits for the rest. The 12 bits count in units of what the instruction loads, and the address must be aligned for it |
| Branches reach 2 GB | Branches reach 128 MB; beyond that they go through a stub of three instructions. Code longer than 48 MB is divided into parts of 48 MB, each followed by 6 MB for the stubs of that part |

Two properties of the published writer had to change. Symbols that mark the end of a piece would belong to the next piece, so four zero bytes follow it. Absolute symbols carry the metadata numbers that reflection data of one unit takes from another.

When a public change in a library makes the C# compiler rebuild downstream projects without changing their code, only their 16-byte module identifier (MVID) changes. The driver replaces those 16 bytes in the cached object file instead of compiling the unit again, and compiles normally if the old MVID is not found uniquely.

## Linking

A real linker is used for one thing: the .NET static libraries and an object file of empty places. It never sees managed code. In that file `__managedcode` carries no instruction flags so Apple's `ld` keeps `__stubs` and `__objc_stubs` within branch range of `__text`; the driver restores the flags after linking. The driver then puts the code of all packages into those places, writes addresses, pointer chains, the unwind table and the signature, and keeps the result as the base. An edit copies the base (a clone on APFS), puts own code into the places left for it, and updates only what changed.

This is more work in the driver than on Linux, where the linker also joins the packages. It was chosen because one edit must be able to replace pieces inside `__unwind_info` and the pointer chains, and only their writer knows where there is room. It also makes the slow step nearly independent of the linker.

The driver keeps no state between edits: every link places all own code again, so an edit cannot inherit a mistake of the one before. It is fast enough because all cores share the work. The names, millions of them in a large app, go into one table where the first file that defines a name wins, whichever thread comes first. The parsed names and pieces of an own object file are kept next to it as `<unit>.o.index`; `ILC_OBJECTS=check` compares them with a fresh parse. The UUID of the program is a hash of its page hashes.

Places for own code are a little larger than needed and grow in steps, so that most edits keep the base. When a step is crossed the base is made again.

Pointers: dyld moves the program to a random address and corrects every pointer. The pointers of a 16 KB page form a chain, each one holding the distance to the next. The driver takes the old pointers of a touched page out of its chain, adds the new ones and links the chain again. Formats 2 and 6 are known; another one means a whole build.

Unwinding: `__unwind_info` is a sorted index over sorted pages. The base leaves free index rows and pages between the packages before and after the place of own code.

Signature: arm64 Macs run only signed code, and the kernel checks each page against a SHA-256 in the signature. The linker writes such an ad-hoc signature itself. The driver hashes only the changed pages. The new file replaces the old one by rename, because the kernel remembers the signature of a file it has run.

The page formats were compared with the open sources of [dyld](https://github.com/apple-oss-distributions/dyld/blob/main/include/mach-o/fixup-chains.h), [libunwind](https://github.com/llvm/llvm-project/blob/main/libunwind/src/UnwindCursor.hpp), [xnu](https://github.com/apple-oss-distributions/xnu/blob/main/osfmk/kern/cs_blobs.h), [ld64](https://github.com/apple-oss-distributions/ld64) and [lld](https://github.com/llvm/llvm-project/blob/main/lld/MachO/SyntheticSections.cpp). Current Xcode has a newer linker without published source. The Mac check has passed with ld-27200.

## Bundles

The seal of an `.app` is the signature of its main program. That signature also holds hashes of `Info.plist` and of `_CodeSignature/CodeResources`, the list of all other files. The main program is not in that list. After an edit the list stays right, but the new program carries the plain signature of the linker, without those two hashes. The bundle has to be sealed again: `codesign --force --sign - Program.app`. This hashes the whole program and all resources. On a Mac the program also started with the old seal, but `codesign` calls that bundle broken, and sealing is cheap, so the rule is to seal again after every edit. Replace the program by rename first, then sign. A program with entitlements, or signed with a certificate for the keychain or notifications, needs its own identity in that command.

## When it builds as a whole

Anything the driver does not know for certain stops the fast way: an unknown fixup format or relocation, more far branches than a stub place holds, `__eh_frame` above 16 MB, a library that reads data of own code, several chains in one page, a linker that did not sign. The build then runs the published way, slow and complete, and the log says why (`full link: …`).

## Instruction sets

With `IlcInstructionSet=native` the key of a unit includes the features the processor reports. A cache copied to another Mac is compiled again where they differ. Tested on one Linux machine: default and native units live side by side in one cache.

## Without the Apple SDK

On Linux the link needs lists of names that Apple's libraries define. `libSystem.tbd` comes with Zig. For the other libraries `stubs.txt` lists only the names that the .NET static libraries ask for, read from those libraries. Nothing from Apple was downloaded. `loader.c` maps a program, applies the chains, checks nothing about the signature and passes system calls to glibc. It is a testing tool: a server started in it does not stop on a signal, published or separate, and file watching, ICU (the Unicode library) and CryptoKit are missing, so no cryptography was run there. Programs run there with invariant globalization.

## Checks

- `mise run ilc:mac-cross` on Linux: after every edit the program equals a clean build byte for byte, each relocation, pointer, frame and page hash agrees with the object files, and it behaves like the published build. `--planted` puts mistakes into the driver that must be found, `--measure` takes times.
- `mise run ilc:mac-large` on Linux or a Mac: the same for a generated desktop app with 135 projects, Avalonia and ASP.NET Core. The published build of this app does not link with `ld64.lld`, so its behaviour is compared with the same assemblies under the .NET JIT. `--measure` takes times.
- `mise run ilc:mac-check` on a Mac: one command, one report.
- `mise run ilc:mac-report` rebuilds the report, `-- --check` compares it with the data.
