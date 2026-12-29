# Android verification results and faults

Comparison of the Software Factory at Home Gradle engine against clean stock Gradle on open Android projects (Android Gradle plugin).

Machine: Linux 6.x x64, 4 cores, 15.6 GB RAM (cloud VM, not the reference machine; numbers here are not guarantees).
Android SDK: command-line tools 24.0, `platform-tools`, `platforms;android-{34,35,36,36.1,37.0,37.1,37.2}`, `build-tools;{34,35,36,36.1,37}.0.0`, installed under `android-sdk-license` only (outside the repository).

## Compared projects

| Project | Gradle / AGP | Tasks | Result | Engine first / warm / edit / res / new-wt / new-wt-edit (s) | Engine peak PSS (MB) | Stock clean first / warm-step (s) | Data |
|---|---|---|---|---|---|---|---|
| `appintro` | 9.9.4 / 9.5.3 | `:example:assembleDebug :appintro:testDebugUnitTest --tests *LogHelperTest` | Failed (Fault 01) | 107.1 (exit 1) | 2334 | 106.1 (exit 0) | `verify.appintro.assembleDebug.tsv` |
| `appintro` | 9.9.4 / 9.5.3 | `:example:compileDebugKotlin :appintro:testDebugUnitTest --tests *LogHelperTest` | Equal (6/6, 441 files, 0 diffs) | 113.8 / 0.76 / 2.26 / 0.50 / 2.11 / 3.39 | 2459–2625 | 125.1 / 10.9–15.5 | `verify.appintro.tsv` |
| `pokedex-compose` | 9.1.0 / 9.0.1 | `:core:designsystem:compileDebugKotlin :core:network:compileDebugKotlin :core:network:testDebugUnitTest --tests *ApiResponseTest` | Files equal (6/6, 476 files, 0 file diffs; 1 non-deterministic KSP2 AWT stderr NPE on step 1) | 182.5 / 1.41 / 5.13 / 1.36 / 6.83 / 18.91 (settle 22.5) | 4783–5050 | 169.4 / 13.1–15.0 | `verify.pokedex-compose.tsv` |
| `aegis` | 8.14.5 / 8.10.0 | `:app:assembleDebug :app:testDebugUnitTest --tests *HOTPTest` | APK/dex/classes/tests equal; 132 intermediate/blame/desugar files differ (Fault 04) | 171.5 / 3.0 | 3572 | 172.3 | `verify.aegis.assembleDebug.tsv` |
| `aegis` | 8.14.5 / 8.10.0 | `:app:compileDebugJavaWithJavac :app:testDebugUnitTest --tests *HOTPTest` | Classes/tests equal (6/6); 130 intermediate files differ (Fault 04) + `values_values.arsc.flat` on step 4 | 74.6 / 2.69 / 4.90 / 7.26 / 10.42 / 11.77 | 1604–1805 | 49.6 / 21.0–24.5 | `verify.aegis.tsv` |
| `breezy-weather` | 9.9.4 / 9.5.3 | `:weather-unit:compileDebugKotlin :weather-unit:testDebugUnitTest --tests *TemperatureComputingTest` | Equal (6/6, 3,571 files, 0 diffs) | 193.6 / 1.81 / 4.75 / 1.37 / 2.72 / 5.06 | 3864–4113 | 179.5 / 15.6–28.4 | `verify.breezy-weather.tsv` |
| `nowinandroid` | 9.7.1 / 9.3.2 | `:feature:topic:impl:compileDemoDebugKotlin :feature:topic:impl:testDemoDebugUnitTest --tests *TopicViewModelTest` | Step 1 equal (2,183 files, 0 diffs; hit Fault 02 on long path and Fault 03 on `checks.init.gradle`; active-engine Prover exceeded 10 min command cap) | 257.3 / 37.2 (under Fault 02) | 6828–6857 | 273.6 | `verify.nowinandroid.tsv` |

Note: `stock_s` in the TSV files is always a fresh clean stock build (`--no-build-cache`, fresh worktree) for correctness verification against clean stock, not an incremental stock build.

## Projects configured in `verify-android.json` not yet completed

- `streetcomplete` (Gradle 9.7.1, AGP 9.5.3): initial stock probe with JDK 21 failed because `:buildSrc` requires JDK 25; `verify-android.json` was updated to JDK 25, not re-run before the 3-hour budget ended.
- `tusky` (Gradle 8.14, AGP 8.10.0), `antennapod` (Gradle 9.3.1, AGP 9.0.1), `newpipe` (Gradle 9.9.1, AGP 9.5.2), `ankidroid` (Gradle 9.8.0, AGP 9.4.1): pinned and configured with verified unique method and resource edits in `gradle/engine/verify-android.json`, not yet run within the 3-hour budget.

## Faults with minimal reproductions

- `fault-01-aar-resources-transform.md`: `AarResourcesCompilerTransform` crashes on AGP >= 9.3.x (`9.3.2`, `9.5.3`) because `DependencyManagementGradleUserHomeScopeServices.createTransformWorkspaceServices` (`engine.patch:1341-1344`) moves `CacheLayout.TRANSFORMS` to `Engine.shared(...)` (`Engine.java:55-61`), outside `GRADLE_USER_HOME`.
- `fault-02-unix-socket-path-length.md`: `paths::endpoint` (`src/gradle/mod.rs:132`, `src/paths.rs:194-213`) checks `sun_path < 108` without the daemon PID digits that `FrontDoor.java:118-121` appends. For 74–80 byte `SFAH_HOME`, socket binding throws `IOException`, `Engine.start()` is skipped, and every subsequent build stalls 30 s at `src/gradle/start.rs:271`.
- `fault-03-isolated-projects-allprojects.md`: `gradle/engine/gradle/checks.init.gradle:3` and `gradle/engine/java/org/gradle/internal/sfah/Compilers.java:25` call `allprojects`, breaking Gradle Isolated Projects (`nowinandroid`). Also `repositories.init.gradle:7` omits `com.google.firebase` and `com.google.gms` from `plugins.gradle.org` exclusions.
- `fault-04-transforms-path-in-intermediates.md`: On AGP 8.10.0 (`aegis`), relocated transforms paths leak into 132 AGP intermediate/blame/desugar-graph files (plus `values_values.arsc.flat` on incremental resource edit).

## Repeat

```
env -u DOTNET_ROOT ./scripts/mise exec -- dotnet run --file gradle/engine/faults-android/verify-android.cs -- --subject appintro
```
