# Fault 04: Relocated artifact transforms cache leaks `engine-home/gradle/instrumented/.../transforms` into AGP intermediate files and binary desugar graphs (`aegis`)

## Minimal reproduction

- Project: `https://github.com/beemdevelopment/Aegis`
- Commit: `d5b5246efee1fa2c0cf2466e3df87a4f8b33a2f8`
- Gradle: `8.14.5` (JDK `21`, `configurationCache: false`)

Exact commands:

Stock Gradle:
```
GRADLE_USER_HOME=/tmp/repro/stock-home \
JAVA_HOME=<jdk-21> ANDROID_HOME=<android-sdk> \
<gradle-8.14.5>/bin/gradle --console=plain --parallel --no-scan --no-build-cache \
  -Dorg.gradle.vfs.watch=false \
  -I gradle/engine/gradle/repositories.init.gradle \
  -I gradle/engine/gradle/checks.init.gradle \
  :app:assembleDebug :app:testDebugUnitTest --tests '*HOTPTest'
```

Our engine:
```
GRADLE_USER_HOME=/tmp/repro/user-home \
SFAH_HOME=/tmp/repro/engine-home \
SFAH_GRADLE_DIST=<built-engine-8.14.5> \
JAVA_HOME=<jdk-21> ANDROID_HOME=<android-sdk> \
target/release/sfah gradle --console=plain --parallel --no-scan --build-cache \
  -I gradle/engine/gradle/repositories.init.gradle \
  -I gradle/engine/gradle/checks.init.gradle \
  :app:assembleDebug :app:testDebugUnitTest --tests '*HOTPTest'
```

## What stock gives

Two independent clean stock builds (`stock #1` and fresh-daemon `stock #2`) produce byte-for-byte identical outputs across all 3,394 files (`unstable = 0`). All transformed AAR paths point inside `$GRADLE_USER_HOME/caches/8.14.5/transforms/<hash>/transformed/...`.

## What our engine gives

Exit code `0`, `app-debug.apk`, all `.dex` files, `.class` files, `R.jar`, `resources-debug.ap_`, and JUnit XML results are byte-for-byte equal to stock. However, 132 AGP intermediate/report files differ deterministically from stock (confirmed against a second independent stock build):

- `app/build/intermediates/desugar_graph/debug/dexBuilderDebug/out/currentProject/dirs_bucket_{0,1}/graph.bin` (2 binary files embedding `/...engine-home/gradle/instrumented/8.14.5/transforms/...` instead of `/...stock-home/caches/8.14.5/transforms/...`)
- `app/build/intermediates/manifest_merge_blame_file/debug/processDebugMainManifest/manifest-merger-blame-debug-report.txt` and `app/build/outputs/logs/manifest-merger-debug-report.txt` (2 files)
- `app/build/intermediates/source_set_path_map/debug/mapDebugSourceSetPaths/file-map.txt` (1 file)
- `app/build/intermediates/merged_res_blame_folder/debug/mergeDebugResources/out/multi-v2/*.json` (127 files)

Additionally, on step 4 (`edit-resource`, modifying `app/src/main/res/values/strings.xml` incrementally in the same worktree), `app/build/intermediates/merged_res/debug/mergeDebugResources/values_values.arsc.flat` also differed from a clean stock build (while remaining identical to clean stock on steps 1, 2, 3, 5, and 6).

## Cause in the engine source

Same root cause as Fault 01:
- `gradle/engine/java/org/gradle/internal/sfah/Engine.java`, lines 55–61 (`Engine.shared(...)` places shared caches under `$SFAH_HOME/gradle/instrumented/...`).
- `gradle/engine/patches/gradle/engine-8.14.patch`, lines 884–887 (and `engine.patch`, lines 1341–1344) redirect `CacheLayout.TRANSFORMS` from `GRADLE_USER_HOME/caches/<ver>/transforms` to `Engine.shared(<ver>, "transforms")`.
- Note also that `gradle/engine/verify.cs`, line 685 (`Home` regex) only normalizes `(user|stock)-home/caches/<ver>/transforms/<32hex>` and `engine-home/gradle/<hex>`, not `engine-home/gradle/instrumented/<ver>/transforms/<32hex>`, and does not normalize binary `desugar_graph/.../graph.bin`.
