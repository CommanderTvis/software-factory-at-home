## Reading the tables

The edits are one added line: in a crate many others depend on for the build steps, next to the tested function for "edit, one test". Corgi's first build does not include the download of its compiler, zig and libraries. The disk row counts both worktrees' `target` and the shared store, where a setup has one.

The prototype is the one of commit cf5ae4d, before the observer for build scripts and the shared cores. After an edit in place it was slower than stock in both projects (32.6 s against 26.6 s, 23.8 s against 16.6 s), and used more processor time (see `cpu_s` in the data). It is ahead only in a new worktree.

## What the measurement changes in the projects

ruff is changed the same way for all four setups, so that they build the same thing (`Corgi.Common` in `rust/lib/Corgi.cs`):

- `tikv-jemallocator` is replaced by a stub that uses the system allocator. jemalloc's `configure` does not run in Corgi's sandbox on Ubuntu: it finds no `sed`. Declaring the shell commands as `[tools]` in `corgi.toml`, one entry each, got it past `sed`, and it then failed because the bundled zig could not link a program inside the sandbox (`CacheCheckFailed`). We stopped there.
- `ruff_dev` is taken out of the workspace. It compiles its own source path into the program, and Corgi rejects any output that contains the workspace path.

Only the Corgi worktrees get more:

- `rust-toolchain.toml` names the compiler the other setups use.
- `unexpected_cfgs` with `check-cfg` is removed from `[lints]`, which Corgi does not support.
- `corgi.toml` declares the files that compilation reads and that are not `.rs` files of the crate (`rust/corgi-settings/ruff.toml`).

## crates.io is measured without Corgi

It did not build on Ubuntu. What failed:

- several workspace crates include a `README.md` or `.pem` file: fixable with `[extra-inputs]`;
- `openssl-sys` sees no system library: each library, and whatever it depends on, has to be declared in `[libraries]` as a pinned package (`libpq` for diesel would need the same, the build did not get that far);
- `tikv-jemalloc-sys`: as above;
- `libdeflate-sys` does not compile with the bundled zig (`evex512` errors).

The first is routine. The rest is rebuilding a Linux distribution in `corgi.toml`, and the last two are not settled by declaring anything we found. Corgi's README names macOS and NixOS only; other Linux systems are said to be in progress.

## What Corgi does differently from cargo

It is a separate command (`corgi build`, `corgi test`), with no `install` and no third-party subcommands. Differences that change results or make a build fail:

- features are unified over the whole workspace by default, so a `-p` build can compile other code than cargo does;
- build scripts and proc macros run without network, with a short list of variables and only declared files;
- it downloads its own pinned compiler, linker (zig) and system libraries;
- outputs must not contain the workspace path;
- unsupported keys in `.cargo/config.toml` are errors.

So it is not a drop-in, and we do not take it as the engine.

## Worth taking

These are read from the sources, not measured here.

- The sandbox's list of what a build may touch. For us as an observer: an undeclared read keeps the result private or goes into its key.
- One broker for the machine's cores (`src/build/capacity.rs`): a user's runs share them over a socket, a closed connection frees its share, and the broker kills the children of a process that died. It is off unless `CORGI_SHARED_JOBS=1`.
- Waiting for a neighbour: a file lock per build script run and per incremental directory, after which the second process looks in the store again. We saw no such lock for the other compilations.
- Store limits (`src/store_limits.rs`): age-based cleaning, and opt-in minimum free space with eviction beyond what is asked, so that it does not run on every build.
- Cached test results, as far as they go (below).

## What its test cache misses

The key of a test run holds the built test executable and binaries it depends on, the filters and the arguments. Results are read and written only for a run without filters or arguments. The test itself runs outside the sandbox with the caller's environment, and nothing records what it does there. So a changed fixture file, environment variable, external program, service or date can leave an old pass standing. A test that passes or fails by chance is cached on its first pass. We need what the test touched in the key, and filtered runs cached too.
