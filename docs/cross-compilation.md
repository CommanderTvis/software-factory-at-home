# NativeAOT cross-compilation

Software Factory at Home supports cross-compiling .NET 10 and .NET 11 NativeAOT binaries from a single macOS arm64 (or Linux) host without downloading proprietary SDKs or accepting any click-through licences.

This covers both:

- user projects published with `PublishAot=true` through `~/.sfah/front/dotnet` (`src/cross/`), and
- the NativeAOT C# worker (`sfah-worker-native`), build engine (`engine/<SDK>/MSBuild`), and release archives (`scripts/lib/Build.cs`, `packaging/release.cs`).

## Matrix from a macOS arm64 builder

| Target RID | ILC & target static libs | Linker & tools | Sysroot / import libs | Licences (no acceptance needed) |
|---|---|---|---|---|
| `osx-arm64` | Host `runtime.osx-arm64.Microsoft.DotNet.ILCompiler` + `Microsoft.NETCore.App.Runtime.NativeAOT.osx-arm64` | Apple Xcode CLT (`clang`, `dsymutil`, `strip`, `codesign`) | macOS SDK from Xcode CLT | .NET packs: MIT; system tools already on macOS |
| `osx-x64` | Same host ILC + `Microsoft.NETCore.App.Runtime.NativeAOT.osx-x64` | Apple Xcode CLT (`clang --target=x86_64-apple-macos...`, `dsymutil`, `strip`) | Universal macOS SDK from Xcode CLT | .NET packs: MIT; system tools already on macOS |
| `linux-x64` | Same host ILC + `Microsoft.NETCore.App.Runtime.NativeAOT.linux-x64` | `zig 0.17.1` (`zig cc -target x86_64-linux-gnu.2.27`, `zig ar`) + built-in Rust ELF64 strip/debuglink (`src/cross/elf.rs`) | Zig bundled glibc 2.27 ABI stubs (dynamic link only) + `compiler-rt` | .NET packs: MIT; Zig: MIT; LLVM/lld: Apache-2.0 with LLVM Exception; glibc ABI stubs: LGPL-2.1+ (dynamic link) |
| `linux-arm64` | Same host ILC + `Microsoft.NETCore.App.Runtime.NativeAOT.linux-arm64` | `zig 0.17.1` (`zig cc -target aarch64-linux-gnu.2.27`, `zig ar`) + built-in Rust ELF64 strip/debuglink (`src/cross/elf.rs`) | Zig bundled glibc 2.27 ABI stubs (dynamic link only) + `compiler-rt` | Same as `linux-x64` |
| `win-x64` | Same host ILC + `Microsoft.NETCore.App.Runtime.NativeAOT.win-x64` | `zig 0.17.1` (`zig lld-link`, `zig dlltool`, `zig cc`, `zig ar`) | Zig bundled mingw-w64 `.def`/`.def.in` import libs + Software Factory at Home MSVC-ABI CRT shim (`src/cross/win_crt_*.{c,S}`) | .NET packs: MIT; Zig: MIT; LLVM/lld: Apache-2.0 with LLVM Exception; mingw-w64 defs: ZPL-2.1 / Public Domain; CRT shim: MIT |
| `win-arm64` | Same host ILC + `Microsoft.NETCore.App.Runtime.NativeAOT.win-arm64` | `zig 0.17.1` (`zig lld-link`, `zig dlltool`, `zig cc`, `zig ar`) | Same as `win-x64`, plus ARM64 `_Interlocked*` and security-cookie/CFG shims | Same as `win-x64` |

Cross-OS ILC works out of the box in .NET 10.0.15 and .NET 11.0.0: the host ILCompiler pack ships RyuJIT code generators for all six targets, and each target NativeAOT runtime pack bundles its own static runtime, GC, pal, zlib, brotli, and zstd libraries.

## How user `PublishAot` cross-compilation works

When `~/.sfah/front` is first in `PATH` and a user runs `dotnet publish -r <target>` on a project with `<PublishAot>true</PublishAot>`:

1. `sfah` prepares linker shims and `sfah-cross.targets` in `~/.sfah/bin/` (`src/cross/mod.rs`) and injects `CustomAfterMicrosoftCommonTargets` into the `dotnet` environment.
2. `sfah-cross.targets` activates only when `PublishAot` is `true` and `RuntimeIdentifier` differs from the host RID (and for macOS hosts targeting `osx-x64`, leaves Apple's native Xcode CLT toolchain alone).
3. For Linux targets, `sfah-link-linux-<arch>` invokes `zig cc -target <arch>-linux-gnu.2.27` by default, filters host-incompatible flags (`--target=*`, `-fuse-ld=*`, `-Wl,-pie`, `-Wl,--icf=*`), supplies a linker script retaining the `__modules` section, generates a cached dynamic `libz.so` (`SONAME=libz.so.1`) ABI stub when `-lz` is requested (.NET 8 or `UseSystemZlib=true`), and automatically retries against newer glibc baselines (`2.28`, `2.31`, `2.35`, `2.39`) if a prebuilt static `.a` library requires a newer glibc symbol (such as `fcntl64`), printing a single-line notice on `stderr` naming the version, symbol, compatibility impact, and `SFAH_GLIBC`. `sfah-objcopy-linux` (`src/cross/elf.rs`) creates the `.dbg` symbol file, strips the binary, and appends `.gnu_debuglink` with its CRC-32.
4. For Windows targets, `sfah-link-win-<arch>` (`src/cross/windows.rs`) caches generated COFF import libraries (from Zig's mingw-w64 `.def`/`.def.in` files, including on-demand generation for extra Windows DLLs referenced in `link.rsp`) and a minimal MIT-licensed MSVC-ABI CRT static library (`sfah_crt.lib`), strips MSVC-only `/SOURCELINK:` flags from `@link.rsp`, and links with `zig lld-link` to emit a PE32+ executable or DLL plus `.pdb`. `__GSHandlerCheck`, `__GSHandlerCheck_SEH`, and `__GSHandlerCheck_SEH_noexcept` decode the GS unwind metadata (`CookieOffset`, `EHANDLER`/`UHANDLER` bits, optional `HasAlignment` aligned base, and x64 `UNWIND_INFO` `FrameRegister` offset), verify the stack cookie via `__security_check_cookie` (failing fast on corruption), and call `__C_specific_handler` only when the matching handler bit is set. Two known boundaries of the minimal CRT shim: `__GSHandlerCheck_SEH_noexcept` fails fast (`FAST_FAIL_FATAL_APP_EXIT`) on an escaping C++ exception (`0xE06D7363`) instead of invoking a custom `std::terminate_handler`, and ARM64 GS unwind verification assumes the cookie was placed by `sfah_crt.lib`'s `__security_push_cookie` (`cookie ^ (cookie_addr + 8)`).
5. `publish/` includes `zig` and `SFAH_CROSS` / `SFAH_ZIG` / `SFAH_GLIBC` in its environment fingerprint so cross-compiled outputs cache and replay safely.

Cross-linking `osx-arm64` and `osx-x64` from Linux is not supported without Apple's macOS SDK: ILC emits Mach-O objects on Linux, but linking requires Apple frameworks (`CoreFoundation`, `CryptoKit`, `Foundation`, `Network`, `Security`, `GSS`), `libobjc`, `libswiftCore`, `libswiftFoundation`, and `libicucore`, which are not bundled with `zig` (only `libSystem.tbd` is included) and cannot be downloaded without accepting Apple's SDK licence.

Controls:

- `SFAH_CROSS=off` or `-p:SfahCross=false`: disable cross-linking shims and use stock MSBuild behavior.
- `SFAH_CROSS=force` or `-p:SfahCross=force`: force the `zig` cross-linker even when targeting the host RID.
- `SFAH_ZIG=/path/to/zig`: override `zig` discovery (default checks `SFAH_ZIG`, `PATH`, then `mise` installations).
- `SFAH_GLIBC=2.31`: pin the Linux target glibc version and disable automatic fallback from `2.27`.

## How Software Factory at Home ships cross-compiled binaries

- `mise run build:native -- --rid <rid>... [SDK...]` (or `--rid all`) builds `sfah-worker-native` and `engine/<SDK>/MSBuild` into `artifacts/native-files/<rid>/roslyn-<SDK>/`.
- Because Microsoft's official .NET SDK DLLs contain ReadyToRun code specific to each OS and CPU architecture, their raw SHA-256 hashes differ across platforms. When building for a foreign RID, `scripts/lib/Packages.cs` (`TargetSdk`) downloads and verifies (by pinned SHA-512) the official MIT-licensed `.NET SDK` archive for the target RID and extracts only the managed assemblies needed by `worker/known` and `engine/weave`, so the compiled-in SHA-256 tables match the SDK installed on the target machine.
- `mise run release -- --cross-native` builds release archives for all supported platforms (`linux-x64`, `linux-arm64`, `macos-arm64`, `macos-x64`, `windows-x64`, `windows-arm64` on macOS; the four Linux and Windows platforms on Linux) including cross-compiled NativeAOT workers and engines.

## Verification

- Local integration tests (`tests/cross_aot.rs`) verify `front/dotnet publish` of `tests/cross-sample` (CLI arguments, ICU formatting, gzip/brotli, exceptions, TLS threads, SHA-256, loopback sockets, source-generated JSON), compare forced cross-linked host output byte-for-byte with a stock build, validate foreign ELF64/PE32+/Mach-O headers, verify `publish/` cache reuse, and cover `UseSystemZlib=true` (`-lz`), static Linux archives requiring glibc 2.28+ (`fcntl64`), and static Windows libraries referencing `__GSHandlerCheck_SEH`.
- CI proof (`.github/workflows/cross-aot.yml`) builds both `tests/cross-sample` (for `net10.0` and `net11.0`) and our own `sfah-worker-native` and `engine/<SDK>/MSBuild` on `macos-15` (`osx-arm64`) for all six targets, then runs and compares them against native builds on real `macos-15` (arm64 and x64 via Rosetta 2), `ubuntu-22.04`, `ubuntu-22.04-arm`, `windows-2025`, and `windows-11-arm` machines.
