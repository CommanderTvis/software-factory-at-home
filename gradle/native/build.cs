#!/usr/bin/env dotnet
// Собирает Gradle для образа: GraalVM из форка, установку движка, список классов и сам образ.
//
//   mise run gradle:native:build                все шаги
//   mise run gradle:native:build -- install     собрать установку: движок (gradle/engine) и классы, которые нужны только образу
//   mise run gradle:native:build -- graal       собрать GraalVM из форка с патчами
//   mise run gradle:native:build -- classes     снять список классов для образа с учебных сборок на JVM
//   mise run gradle:native:build -- image [--quick] [--symbols]    собрать образ; --symbols — для perf, gdb и снимков кучи
//   mise run gradle:native:build -- programs [--quick]    собрать программы, которые сборки запускали на JVM (компилятор Kotlin)
//   mise run gradle:native:build -- save        записать правки клона GraalVM в patches/
//
// Патчи к самому Gradle лежат в gradle/engine/patches: образ и движок на JVM собираются из одних исходников.
#:include lib/Runner.cs
#:include build/Steps.cs
#:include ../../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:build -- [graal|install|classes|image|programs|save] [--quick] [--symbols]", [], ["--quick", "--symbols"]);
    switch (options.Rest.FirstOrDefault() ?? "all")
    {
        case "all":
            Build.GraalVm();
            Build.Install();
            Build.TrainClasses();
            Build.NativeImage(false);
            break;
        case "graal": Build.GraalVm(); break;
        case "install": Build.Install(); break;
        case "classes": Build.TrainClasses(); break;
        case "image": Build.NativeImage(options.Has("--quick"), options.Has("--symbols")); break;
        case "programs": Build.Programs(options.Has("--quick")); break;
        case "save": Build.Save(); break;
        case var step: throw new Refusal($"нет шага {step}");
    }
});
