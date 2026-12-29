# Fault 03: `allprojects` in `checks.init.gradle` and `Compilers.java` breaks Gradle Isolated Projects (Now in Android)

## Minimal reproduction

- Project: `https://github.com/android/nowinandroid`
- Commit: `2982e63cb691ad49cd009aab43dc206fee6699c2`
- Gradle: `9.7.1` (AGP `9.3.2`, JDK `21`, `org.gradle.isolated-projects=true` in `gradle.properties`)

Exact command (using the existing harness init script `gradle/engine/gradle/checks.init.gradle`):
```
GRADLE_USER_HOME=/tmp/repro/user-home \
JAVA_HOME=<jdk-21> ANDROID_HOME=<android-sdk> \
<gradle-9.7.1>/bin/gradle --console=plain --parallel --no-scan --configuration-cache \
  -I gradle/engine/gradle/repositories.init.gradle \
  -I gradle/engine/gradle/checks.init.gradle \
  :feature:topic:impl:compileDemoDebugKotlin :feature:topic:impl:testDemoDebugUnitTest --tests '*TopicViewModelTest'
```

## What stock gives (without `checks.init.gradle`, or using `beforeProject`)

Exit code `0` (`BUILD SUCCESSFUL`). All tasks and `*TopicViewModelTest` pass under `org.gradle.isolated-projects=true`.

## What happens with `checks.init.gradle` and in native-image `Compilers.java`

1. `gradle/engine/gradle/checks.init.gradle`, line 3–4 fails configuration immediately under Isolated Projects:
   ```
   1 problem was found storing the configuration cache.
   - Initialization script '.../gradle/engine/gradle/checks.init.gradle': line 4:
     Project ':' cannot access 'Project.tasks' functionality on subprojects via 'allprojects'
   ```
2. The same cross-project violation exists in the engine itself when running as a GraalVM native image:
   `gradle/engine/java/org/gradle/internal/sfah/Compilers.java`, lines 23–27:
   ```java
   public static void install(GradleInternal gradle) {
       if (SingleClassLoader.isNativeImage()) {
           gradle.allprojects(Compilers::project);
       }
   }
   ```
   Using `gradle.allprojects(...)` from `gradle/engine/init/sfah.gradle` (line 4) violates Gradle Isolated Projects in the same way whenever `SingleClassLoader.isNativeImage()` is true; `gradle.beforeProject(...)` is the Isolated-Projects-compatible hook.
3. Separately, `gradle/engine/gradle/repositories.init.gradle`, lines 7 and 21–26 prepends `gradlePluginPortal()` before `google()` and only excludes `['com.android', 'androidx']` from `plugins.gradle.org`. On cloud VMs where Maven Central returns HTTP 429, Google-Maven-only plugins used by Android apps (`com.google.firebase.crashlytics`, `com.google.gms.google-services`) fail plugin resolution via the plugin portal redirect before Gradle checks `google()`.
