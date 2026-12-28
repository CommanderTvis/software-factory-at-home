# Gradle

A drop-in replacement for the Gradle of a project: the same commands, build scripts and plugins. `sfah gradle` runs it.

- [engine](engine): patches and classes put in front of the project's own Gradle version, the comparison with stock Gradle and the measurements. Results: [builds](../docs/gradle-builds.md), [Kotlin](../docs/gradle-kotlin.md).
- [restore](restore): the loader that downloads dependencies through the common daemon. Experimental, off by default. Results: [restore](../docs/gradle-restore.md).
- [native](native): a Gradle daemon built as a native image. An experiment, not shipped.

The type check of Kotlin without Gradle is in [kotlin](../kotlin).
