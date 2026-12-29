# Fault 02: Unix domain socket path overflows Linux 108-byte `sun_path` limit when `FrontDoor` appends the daemon PID, silently disabling the engine and stalling every build by 30 s

## Minimal reproduction

Any Android (or Gradle) project when `SFAH_HOME` has length 74–80 bytes on Linux (for example, `SFAH_HOME=/home/antigravity/.cache/sfah-gradle/verify-android/breezy-weather.engine-home`, 80 bytes):

- Project: `https://github.com/breezy-weather/breezy-weather`
- Commit: `1fa6ac411c8d96887199faf564bc33050dc3ab15` (also observed on `skydoves/pokedex-compose` and `android/nowinandroid`)
- Gradle: `9.9.4` (also affects `9.1.0`, `9.7.1`, and all other versions)

Exact commands:
```
SFAH_HOME=/home/antigravity/.cache/sfah-gradle/verify-android/breezy-weather.engine-home \
GRADLE_USER_HOME=/tmp/repro/user-home \
JAVA_HOME=<jdk-21> ANDROID_HOME=<android-sdk> \
SFAH_GRADLE_DIST=<built-engine-9.9.4> \
target/release/sfah gradle --console=plain --no-scan --build-cache \
  -I gradle/engine/gradle/repositories.init.gradle :weather-unit:preBuild
# Run the exact same command a second time (nothing changed):
```

## What stock gives (and what our engine gives with a shorter `SFAH_HOME`, e.g. `/tmp/repro/eh`)

- With a short `SFAH_HOME` (e.g. `/tmp/repro/eh`): the second run connects to the front-door socket and completes in `1.35 s`.
- With stock Gradle: warm daemon completes without any 30 s stall.

## What our engine gives with a 74–80 byte `SFAH_HOME`

- On the first build, the daemon fails to bind its Unix domain socket, silently skips `Engine.start(...)`, and runs without the engine (`Prover`, `NeighbourStep`, `BaseStep`, and shared configuration cache are all inactive).
- On every subsequent build (even with nothing changed and all tasks `UP-TO-DATE`), `sfah gradle` finds no `.sock` file, spawns another daemon via `start_direct`, polls for 30 seconds waiting for a socket that can never be bound, times out, and falls back to the JVM client — adding a 30 s stall to every build and leaking extra Gradle daemon processes.
- Observed warm `nothing-changed` wall times when `SFAH_HOME` fell into the 74–80 byte range:
  - `pokedex-compose` (81-byte `SFAH_HOME`): `31.95 s` (Gradle itself reported `BUILD SUCCESSFUL in ~1 s`; step 3 `edit-method` reported `BUILD SUCCESSFUL in 7 s` while wall time was `39.12 s`)
  - `breezy-weather` (80-byte `SFAH_HOME`): `32.75 s` (`nothing-changed`), `35.17 s` (`edit-method`). Shortening `SFAH_HOME` to 56 bytes (`~/.cache/sfah-gradle/va/breezy-weather.e`) dropped the exact same 6-step run to `1.81 s` (`nothing-changed`), `4.75 s` (`edit-method`), `1.37 s` (`edit-resource`), `2.72 s` (`new-worktree`), and `5.06 s` (`new-worktree-edit`), confirming a `30.94 s` overhead per build.
  - `nowinandroid` (78-byte `SFAH_HOME`): `37.2 s`

## Cause in the engine source

1. `src/gradle/mod.rs`, lines 132–135:
   ```rust
   let endpoint = paths::endpoint(home, &format!("g{name}-"))?;
   let prefix = endpoint.trim_end_matches(".sock").to_string();
   ...
   place.tell("door", &place.prefix)?;
   ```
   `paths::endpoint` (`src/paths.rs`, lines 194–213) tests `fits_socket(&run.join(format!("{name}.sock")))` against `SOCKET_PATH = 108` (`104` on macOS/BSD), without accounting for the daemon PID digits that `FrontDoor` appends later (up to 7 digits on Linux with `pid_max = 4194304`).
2. `gradle/engine/java/org/gradle/internal/sfah/FrontDoor.java`, lines 118–129:
   ```java
   Path address = Path.of(Files.readString(place).trim() + ProcessHandle.current().pid() + ".sock");
   ...
   server.bind(UnixDomainSocketAddress.of(address));
   ...
   Engine.start(registry.getParent(), userHome.getPath());
   ```
   When `<SFAH_HOME>/run/g<16-hex>-.sock` is 101–107 bytes, `fits_socket` returns `true` (so `short_run` is not used), but appending a 5–7 digit PID pushes `address` to `>= 108` bytes. `server.bind(...)` throws `IOException` (path too long for `sun_path`), which is caught at line 127 before `Engine.start(...)` at line 123 is reached.
3. `src/gradle/mod.rs`, lines 73–83 and `src/gradle/start.rs`, line 271: because no `.sock` file exists, every subsequent `sfah gradle` call invokes `starter.start_direct(...)`, spawns another daemon that also fails to bind, waits `Duration::from_secs(30)` at `src/gradle/start.rs:271`, and falls back to the JVM client.
