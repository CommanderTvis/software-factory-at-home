# Patches to Gradle

Changes to Gradle, licensed like Gradle itself under the [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0). Copyright of Gradle: the original author or authors.

The patched program is not an official Gradle and is not endorsed by Gradle, Inc. Gradle is a trademark of Gradle, Inc.

`engine.patch` changes the files of Gradle 9.9, `engine-<line>.patch` those of an older line. The new classes are in `../../java` (seen by the whole daemon) and `../../plugins` (seen by the modules in `lib/plugins`). `mise run gradle:build` (or `-- --version <ver>`) applies the patch to the sources, compiles the changed files only and puts them into three jars in `lib/sfah`, first in the class path: `patched.jar`, `patched-plugins.jar` and `patched-workers.jar` for the processes that run tests. The jars of Gradle stay the same bytes, because Gradle computes cache keys from them. Edit the sources in the work folder and write them back with `mise run gradle:build -- save`.

What the changes are for:

- start and AOTCache: `BuildLayoutParameters`, `ProcessBootstrap`, `DefaultDaemonStarter`, `DaemonParameters`, `DaemonMain`, `Daemon`, `DefaultClassLoaderRegistry`, `BuildEnvironmentConfigurationConverter`, `LayoutToPropertiesConverter`, `ExecuteBuild`
- shared configurations and script classes: the files of the `configuration-cache` modules, `TextResourceScriptSource`
- expired snapshots and dynamic versions: `ConfigurationCacheFingerprint`, `ConfigurationCacheFingerprintChecker`, `ConfigurationCacheFingerprintController`, `ConfigurationCacheFingerprintWriter`, `RemoteScriptUpToDateChecker`, `DefaultCacheAwareExternalResourceAccessor`, `CachingModuleComponentRepository`, `DefaultExternalResourceArtifactResolver`, `ResourceVersionLister`
- shared outputs and instrumented plugin classes: `ExecutionBuildServices`, `DefaultTaskCacheabilityResolver`, `VirtualFileSystemServices`, `DefaultClasspathTransformerCacheFactory`, `DefaultGeneratedGradleJarCache`, `GradleUserHomeScopeServices`, `DependencyManagementGradleUserHomeScopeServices`
- tests: `DefaultTestExecuter` (classes that cannot hold a test chosen by a pattern are not loaded), `ClassTestSelectionMatcher`, `SystemApplicationClassLoaderWorker`, `ApplicationClassesInSystemClassLoaderWorkerImplementationFactory`, `ExecHandleRunner`

## Version coverage

`versions.json` lists the releases that are covered, with their line and the checksum of the stock archive: 8.13, 8.14, 9.0 to 9.3 and 9.6 to 9.9. All releases of a line use the same patch; `mise run gradle:build -- check 9.8.0` tries the patch on one of them. A listed release is not always a tested one: see the table below. `--version 9.6.1` builds one of them, `SFAH_GRADLE_VERSION=9.6.1` makes the tests and the comparison use it.

The patches for 8.9 to 8.12, 9.4 and 9.5 compile, but these lines are not in `versions.json`, so their projects run on their own Gradle: 8.9 and 8.10 passed `gradle:test` and still need the traps, 8.11 and 8.12 passed the traps and still need all of `gradle:test`, 9.4 and 9.5 need both.

The own classes are the same for all lines. Where Gradle itself differs, the difference is behind a small class, and `../../compat/<line>/` holds the copy for that line and all older ones, up to the next copy:

- `Startup` (9.7 and older): the arguments of the daemon process are a Kryo record and not the text of `DaemonProcessArguments`.
- `Printer` (9.5 and older): other constructor of `OutputEventRenderer`.
- `Contexts` (9.3 and older): other names of the contexts that the steps of a task pass on.
- `Works` (9.2 and older): inputs and outputs of a unit of work are visited through nested interfaces.
- `Sieve` (9.2 and older): tests are classes only and pass through a `TestClassProcessor`.
- `Criteria` (9.1 and older): the client does not tell the daemon that JVM criteria are configured. In 8.10 and older the client also adds the default daemon options after it has read its arguments.
- `Failures` (8.14 and older): other constructor of `BuildExceptionReporter`.
- `Slot` (8.11 and older): a configuration cache key has one folder, so a shared entry takes the place of the own one while it is checked.
- `RelocatingStrings` (8.10 and older): an entry has no separate table of strings.
- `PositionAwareEncoder` (8.9): the interface came with 8.10.

Tested in the 9.x lines, on the newest release of each: `gradle:test` is the test suite of the engine, "traps" is `mise run gradle:verify -- --subject traps --steps 15 --seed 1`, 52 steps against stock Gradle. No finished run found a difference. "Passed" is for the engine of commit 83545a6, "earlier" for an engine before it. After 83545a6 `FrontDoor` and `Criteria` changed for Gradle 8; for 9.x the call stays the same, but no 9.0 to 9.8 engine has been built since.

| Release | `gradle:test` | Traps | Real project |
| --- | --- | --- | --- |
| 9.8.2 | passed | passed | - |
| 9.7.1 | passed | passed, earlier | - |
| 9.6.1 | passed, earlier | not run | - |
| 9.5.1 | not run | not run | - |
| 9.4.1 | not run | not run | - |
| 9.3.1 | passed, earlier | not run | - |
| 9.2.1 | passed, earlier | passed, earlier | turbine, earlier |
| 9.1.0 | passed, earlier | passed, earlier | - |
| 9.0.0 | passed | passed | turbine, earlier |

The other releases of these lines (9.8.1, 9.8.0, 9.7.0, 9.6.0, 9.3.0, 9.2.0) were compiled only, with earlier engines. 9.9.1 was not even compiled.

Further differences are in the patches only: up to 9.4 the transforms of the user home and the environment of the client reach the engine in another way, up to 9.3 a pattern of tests is matched by `TestSelectionMatcher`, and 9.0 has no record of the single Gradle properties that a build script reads, so a configuration there depends on all of them, as it does in stock 9.0.

Gradle 8 also runs on Java 8 and 11, and the own classes need Java 17. If the client or the daemon uses an older Java, that build is one by stock Gradle. Up to 8.11 stock Gradle does not notice that a `buildSrc` has appeared after a configuration was stored; with the engine it is an input of the configuration, as in 8.12, because an entry can come from a worktree without one. Bugs are planted into the same places; where an older Gradle has the code in another file, `file-older` in `bugs.json` names it.

The patches from 9.1 on also carry what the native image needs: `ProcessBootstrap`, `DefaultDaemonStarter`, `DaemonParameters`, `DefaultClassLoaderRegistry`, `ClassLoaderVisitor`, `CurrentGradleInstallationLocator` and the monitoring of the garbage collector. On a JVM these changes do nothing. The image contains Java 25, and Gradle runs on Java 25 only from 9.1 on, so 8.13 to 9.0 stay on the JVM.
