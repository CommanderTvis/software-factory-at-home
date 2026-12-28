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

Every release of 9.0 to 9.9 is covered. `versions.json` lists them with their line and the checksum of the stock archive. All releases of a line use the same patch; `mise run gradle:build -- check 9.8.0` tries the patch on one of them. The newest release of every line is tested with `mise run gradle:test` and the traps of `mise run gradle:verify`, and with projects that pin a release of the line: their results are in `../../results` with the version of Gradle in the passport. `--version 9.6.1` builds one of them, `SFAH_GRADLE_VERSION=9.6.1` makes the tests and the comparison use it.

The own classes are the same for all lines. Where Gradle itself differs, the difference is behind a small class, and `../../compat/<line>/` holds the copy for that line and all older ones, up to the next copy:

- `Startup` (9.7 and older): the arguments of the daemon process are a Kryo record and not the text of `DaemonProcessArguments`.
- `Printer` (9.5 and older): other constructor of `OutputEventRenderer`.
- `Contexts` (9.3 and older): other names of the contexts that the steps of a task pass on.
- `Works` (9.2 and older): inputs and outputs of a unit of work are visited through nested interfaces.
- `Sieve` (9.2 and older): tests are classes only and pass through a `TestClassProcessor`.
- `Criteria` (9.1 and older): the client does not tell the daemon that JVM criteria are configured.

Further differences are in the patches only: up to 9.4 the transforms of the user home and the environment of the client reach the engine in another way, up to 9.3 a pattern of tests is matched by `TestSelectionMatcher`, and 9.0 has no record of the single Gradle properties that a build script reads, so a configuration there depends on all of them, as it does in stock 9.0.

`gradle/native/patches/gradle` changes some of the same files: `ProcessBootstrap`, `DefaultDaemonStarter`, `DaemonParameters` and `DefaultClassLoaderRegistry`. A native image needs both changes in them. They touch how the class path of the daemon is put together, so they have to be merged by hand.
