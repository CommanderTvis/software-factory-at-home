#!/usr/bin/env dotnet
// Собирает sfah на Linux, macOS и Windows. Устройство цепочки: lib/Build.cs.
//
//   dotnet run --file scripts/build.cs                      всё, результат в artifacts/dist
//   dotnet run --file scripts/build.cs -- fetch [SDK...]    только исходники Roslyn с патчами, .roslyn/<SDK>
//   dotnet run --file scripts/build.cs -- roslyn [SDK...]   и Roslyn с патчами, artifacts/roslyn/<SDK>
//   dotnet run --file scripts/build.cs -- worker [SDK...]   и воркер, artifacts/workers/roslyn-<SDK>
//   dotnet run --file scripts/build.cs -- native [--rid RID...] [SDK...]   он же с движком в машинном коде, artifacts/native-files/<платформа>
//   dotnet run --file scripts/build.cs -- kotlin            только воркер Kotlin, artifacts/workers/kotlin
//   dotnet run --file scripts/build.cs -- gradle            только файлы движка Gradle, artifacts/gradle/<версия>
#:include lib/Build.cs

return Host.Script(() => Build.Step(args.FirstOrDefault() ?? "dist", args.Skip(1).ToList()));
