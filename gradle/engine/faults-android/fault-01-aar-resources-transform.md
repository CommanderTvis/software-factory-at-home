# Fault 01: `AarResourcesCompilerTransform` fails because artifact transforms cache is moved out of `GRADLE_USER_HOME`

## Minimal reproduction

- Project: `https://github.com/AppIntro/AppIntro`
- Commit: `85054d3308960d2975226038837b3b8993193d75`
- Gradle: `9.9.4` (AGP `9.5.3`, JDK `21`)

Exact commands (from a clean checkout of the commit, with `ANDROID_HOME` pointing to an Android SDK with `platforms;android-36`, `build-tools;36.0.0`, and `GRADLE_USER_HOME` separate from `SFAH_HOME`):

Stock Gradle:
```
GRADLE_USER_HOME=/tmp/repro/stock-home \
JAVA_HOME=<jdk-21> \
ANDROID_HOME=<android-sdk> \
<gradle-9.9.4>/bin/gradle --console=plain --parallel --no-scan --no-build-cache \
  -Dorg.gradle.vfs.watch=false --configuration-cache \
  -I gradle/engine/gradle/repositories.init.gradle \
  -I gradle/engine/gradle/checks.init.gradle \
  :example:assembleDebug :appintro:testDebugUnitTest --tests '*LogHelperTest'
```

Our engine:
```
GRADLE_USER_HOME=/tmp/repro/user-home \
SFAH_HOME=/tmp/repro/engine-home \
SFAH_GRADLE_DIST=<built-engine-9.9.4> \
JAVA_HOME=<jdk-21> \
ANDROID_HOME=<android-sdk> \
target/release/sfah gradle --console=plain --parallel --no-scan --build-cache \
  --configuration-cache \
  -I gradle/engine/gradle/repositories.init.gradle \
  -I gradle/engine/gradle/checks.init.gradle \
  :example:assembleDebug :appintro:testDebugUnitTest --tests '*LogHelperTest'
```

## What stock gives

Exit code `0` (`BUILD SUCCESSFUL`). `:example:processDebugResources`, `:example:assembleDebug`, and `:appintro:testDebugUnitTest` all succeed. Two independent clean stock builds also succeed identically.

## What our engine gives

Exit code `1` (`BUILD FAILED`) on `:example:processDebugResources`:

```
Execution failed for task ':example:processDebugResources' (registered by plugin 'com.android.internal.application').
> Could not resolve all files for configuration ':example:debugRuntimeClasspath'.
   > Failed to transform appcompat-resources-1.7.1.aar (androidx.appcompat:appcompat-resources:1.7.1) to match attributes {artifactType=android-compiled-dependencies-resources, ...}.
      > Execution failed for AarResourcesCompilerTransform: .../engine-home/gradle/instrumented/9.9.4/transforms/89332e5f98f2bb5f7da1bde5cccd88fa/transformed/appcompat-resources-1.7.1.
         > Unable to locate resourceFile (.../engine-home/gradle/instrumented/9.9.4/transforms/89332e5f98f2bb5f7da1bde5cccd88fa/transformed/appcompat-resources-1.7.1/res/drawable/abc_vector_test.xml) in source-sets.
```

Stack trace:
```
Caused by: java.lang.IllegalArgumentException: Unable to locate resourceFile (.../engine-home/gradle/instrumented/9.9.4/transforms/.../transformed/core-1.19.1/res/drawable-mdpi-v4/notification_bg_normal.9.png) in source-sets.
    at com.android.ide.common.resources.RelativeResourceUtils.getRelativeSourceSetPath(RelativeResourceUtils.kt:48)
    at com.android.ide.common.resources.CompileResourceRequest.sourcePath_delegate$lambda$0(CompileResourceRequest.kt:72)
    at com.android.builder.internal.aapt.v2.AaptV2CommandBuilder.makeCompileCommand(AaptV2CommandBuilder.kt:71)
```

## Cause in the engine source

- `gradle/engine/java/org/gradle/internal/sfah/Engine.java`, lines 55–61: `Engine.shared(String... parts)` puts shared caches under `home.getParent().resolve("instrumented")` (`$SFAH_HOME/gradle/instrumented/...`), which is outside `GRADLE_USER_HOME`.
- `gradle/engine/patches/gradle/engine.patch`, lines 1326–1345 (patching `platforms/software/dependency-management/src/main/java/org/gradle/api/internal/artifacts/DependencyManagementGradleUserHomeScopeServices.java`, method `createTransformWorkspaceServices`): when `Engine.isActive()`, Gradle's artifact transform cache (`CacheLayout.TRANSFORMS`) is redirected from `$GRADLE_USER_HOME/caches/<version>/transforms` to `Engine.shared(gradleVersion, "transforms")`.
- The same patch is present in all version patches (`engine-8.9.patch` through `engine-9.8.patch`, plus `engine.patch`).

AGP's `com.android.build.gradle.internal.dependency.AarResourcesCompilerTransform` compiles resources extracted from AARs by `ExtractAarTransform` (which writes into Gradle's artifact transform cache). It builds a source-set map via `AarResourcesCompilerTransformKt.gradleHomeSourceSetMap(parameters.getGradleUserHomePath().get())` -> `mapOf("gradleHome-0" to gradleUserHome)` and passes it to `RelativeResourceUtils.getRelativeSourceSetPath(resourceFile, map)`, which requires `resourceFile.absolutePath.startsWith(gradleUserHome)`. Because the engine relocated the transforms cache outside `GRADLE_USER_HOME`, every AAR resource compilation in AGP fails with `IllegalArgumentException`.

## Impact and AGP version boundary

Inspected `com.android.build.gradle.internal.dependency.AarResourcesCompilerTransform` bytecode across downloaded AGP versions:
- AGP `8.10.0`: does not call `gradleHomeSourceSetMap` (builds succeed, but leak relocated transform paths into intermediates — see Fault 04).
- AGP `9.0.1`: does not call `gradleHomeSourceSetMap` (`skydoves/pokedex-compose` `:app:assembleDebug` passed on the engine).
- AGP `9.3.2` (`android/nowinandroid`): calls `gradleHomeSourceSetMap(gradleUserHome)`.
- AGP `9.5.3` (`AppIntro/AppIntro`, `breezy-weather/breezy-weather`, `StreetComplete/StreetComplete`): calls `gradleHomeSourceSetMap(gradleUserHome)`.

Affects every Android build on AGP >= 9.3.x that runs `AarResourcesCompilerTransform` (i.e., `assembleDebug` / `processDebugResources` on Android applications with AAR dependencies) whenever `SFAH_HOME` is not inside `GRADLE_USER_HOME` (which is always the case by default: `~/.cache/sfah` vs `~/.gradle`).

