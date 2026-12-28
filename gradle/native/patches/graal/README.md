# Patches to GraalVM

Changes to the GraalVM fork at the commit pinned in `../../pins.json`. Every file they touch belongs to Substrate VM and carries its notice: Copyright (c) Oracle and/or its affiliates, [GPL version 2 only with the Classpath Exception](https://github.com/CommanderTvis/graal/blob/78505d07d5e36f692ce14be57a35037f0e280061/substratevm/LICENSE). These patches are under the same licence. Keep them apart from the patches to Gradle, which are Apache-2.0.

`mise run gradle:native:build -- graal` applies them to its own clone. They are never pushed to the fork.

The files were changed for Software Factory at Home in December 2026; `git log` of this folder has the exact dates. GPL section 2(a) asks for this notice, so carry it into a published source tree.
