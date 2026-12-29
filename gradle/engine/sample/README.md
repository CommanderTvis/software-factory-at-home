# Traps

A small build for `gradle/engine/verify.cs`. Each task in `buildSrc` is a way to get a neighbour's result wrong: a path or the folder's name inside the output, an undeclared environment variable, a folder whose files come and go, an executable file, a file read while the project is configured, the place of a transformed library in the Gradle user home. The tasks `outside*` are checks of five kinds that read a file outside the project: a test, a Java program, a command, a script and a check of a plugin.
