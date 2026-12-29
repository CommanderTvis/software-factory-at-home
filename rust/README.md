# Rust worktrees: prototype and measurements

The question and the answer are in [docs/rustc-worktrees.md](../docs/rustc-worktrees.md). This folder is a prototype. Nothing in Software Factory at Home uses it.

## Try it

```
mise run rust:build
cd your-project
/path/to/artifacts/rust/bin/sfah-rust check
git worktree add ../second && cd ../second
/path/to/artifacts/rust/bin/sfah-rust check
```

The first command builds everything once. The second worktree starts from its results. `build` and `test` work the same way, also with `--release`, `--profile` and `--target`. Linux only, tested with rustc 1.101.0. With another version the part that needs its own compiler driver switches itself off. If you set your own target folder, compiler wrapper or `RUSTC_BOOTSTRAP`, stock cargo runs as is.

Results also go to a store outside the project, `~/.cache/sfah-rust-store`, so a deleted `target` comes back without compiling. `SFAH_RUST_STORE` names another folder. It should be on the same disk as the projects: then libraries are linked, not copied. The store keeps the last four results of each crate and one copy of `target` for each worktree. After a build, at most once an hour, it is cleaned: the copies of deleted worktrees go, except the last one of a repository that has no other, and above the limit whatever was not used for the longest time. The limit is 50 GB or a fifth of the disk, `SFAH_RUST_STORE_LIMIT` sets another number of gigabytes, `0` none. `sfah-rust clean-store` does it at once. A file that a living `target` still links to takes its place there also after it has left the store.

`SFAH_RUST_LOG=file` writes what happened to each crate and why. `SFAH_RUST_OFF=driver` uses only the stock compiler, `SFAH_RUST_OFF=seed` does not copy `target`, `SFAH_RUST_OFF=store` keeps nothing outside `target`, `SFAH_RUST_OFF=observe` trusts what build scripts and macros declare.

## What is where

- `driver/front`: the command, and the program cargo calls instead of rustc. `seed.rs` prepares a new worktree, `compile.rs` decides whether a crate has to be compiled, `record.rs` is what is stored about each crate, `store.rs` keeps results outside `target`, `observe.rs` finds out what build scripts and macros read, `limit.rs` keeps that store small.
- `driver/rustc`: the same rustc, which also writes the hash of the interface of a crate.
- `driver/metadata`: builds the patched copy of the compiler's crate `rustc_metadata`.
- `patches/<release>`: the patches. The sources come from the rustup component `rustc-dev`, nothing of the compiler is stored here.
- `fixture`: a small project in which every crate hides something a cache could miss.
- `subjects.json`: the real projects, their commits and the measured edits.
- `probes`, `suites.json`, `suites`: tests that show whether another code generator makes correct code: our own, and those of public crates with their pinned dependencies.
- `remote.md`: a design note on sharing the store between machines. Nothing of it is built.

## Commands

- `mise run rust:build` builds the prototype in `artifacts/rust/bin`. It adds `rustc-dev` and `llvm-tools` to the toolchain if they are missing.
- `mise run rust:verify` compares its answers with stock cargo. `-- --plant` checks the comparison itself with planted bugs, `-- --subject ruff` uses a real project.
- `mise run rust:proof -- just` compares the prototype with stock cargo on an open project from `projects.txt`: the first build, a new worktree, random edits, all tests. `.github/workflows/rust-proof.yml` runs one job for each project.
- `mise run rust:measure` measures all setups. It takes hours and needs root and cgroup v1; crates.io needs `libpq-dev`. `-- --out folder --runs 1 --setup prototype` is a short trial.
- `mise run rust:measure -- --mbx` measures mbx into files of its own, because its version is newer than the rest of the series.
- `mise run rust:compare` measures Corgi next to stock cargo, the prototype and mbx, one run per case, and needs 25 GB of free disk. `-- --report` writes [corgi.md](corgi.md).
- `mise run rust:hits` measures the case in which nothing changed: the same worktree, a deleted `target`, another worktree.
- `mise run rust:backends` measures Cranelift, Forge, mold and Wild in place of LLVM and lld, alone and with the prototype. `mise run rust:backend-tests` compares test results of programs made by Forge and Cranelift with LLVM. Both install the pinned releases through mise and rustup and take hours.
- `mise run rust:hazards` shows which existing setups give wrong answers.
- `mise run rust:report` builds the document from `results`, `-- --check` compares.

## How it decides

A crate is not compiled again if all of this holds: the same compiler, flags and cargo variables; the same content of every file the compiler read and the same files in the package; the same variables the code read; the folder is not in the result, or it is the same folder, or it came there from a library that is itself the same; and every loaded crate is the same or, in `check`, has the same interface hash. A crate that printed warnings is reused, and its warnings are repeated, only if nothing under it changed at all, because warnings show line numbers.

The result comes from `target` or, if that one does not fit, from the store. A build script is judged by the content of the files it named, not by their times.

On Linux the prototype also notes what build scripts and procedural macros read without telling cargo or the compiler: files, listed folders, environment variables, including those of the programs they start. This never fails a build. A result with undeclared inputs is taken to another worktree or from the store only if these inputs are the same there. A result that used the network or a program that cannot be watched stays in its own worktree. In the same worktree the rules of stock cargo hold, so an undeclared input is not noticed there, as with stock cargo. The library `engine/trace` does the watching through `LD_PRELOAD`. It does not see raw system calls, nor a program that walks through all variables instead of asking for one, and `/proc`, `/sys`, `/dev` and the look of the terminal are left out on purpose. Random bytes are not noticed either: LLVM takes some for the names of its temporary files in every compilation. Macros of external crates are not watched, only those used in the workspace. The idea of holding build scripts to their inputs comes from [Corgi](https://github.com/zed-industries/corgi), which makes undeclared files invisible instead; no code was taken. On macOS nobody watches yet: an undeclared input that changed goes unnoticed in a new worktree too, where stock cargo would build from nothing. `rust:verify` leaves those cases out there and says how many.

A build compares the libraries themselves. rustc puts a random word into the names of the object files inside a library, so two equal builds give different files; the word is left out of the comparison. The compiler also gets the output folder as a relative path. With debug information on, rustc takes the full path for an input of all machine code and in another worktree would make it again, byte for byte the same.

The interface hash is the hash of the crate's metadata, the file other crates read, written by the compiler's own code with a few changes. Positions in the source are left out. Bodies of `const fn` stay, because other crates run them. Of an `async fn` only the layout of its future stays. The numbers of macro expansions follow first use. Anything a new compiler version adds to the metadata gets into the hash by itself.

When a crate is skipped, its metadata still names the old hashes of the crates it uses, and the compiler would refuse to load it. They are replaced in a copy of the file. If the metadata points into the source of a changed crate, which happens with exported macros, the crate is skipped only if that source file is the same and has the same number.

Cargo starts dependent crates when it hears that metadata is ready. In `check` the program holds this message until the record is written, otherwise a dependent crate could read an old one.

Two things still differ from stock cargo on purpose. The hash in the name of a unit's folder under `target` is another one. And `file!()` and panic messages in a file made by a build script show its path from the workspace root (`./target/...`), not the full path, so that the program does not depend on the worktree.

To change the patch: edit the files in `rust/.rustc/<release>`, then `git -C rust/.rustc/<release> diff > rust/patches/<release>/0001-interface-hash.patch`. To see why a hash changed, set `SFAH_INTERFACE_RAW` to a folder and compare the files.
