#!/usr/bin/env dotnet
// Собирает Gradle для образа: GraalVM из форка, установку движка, список классов и сам образ.
//
//   mise run gradle:native:build                все шаги
//   mise run gradle:native:build -- install     собрать установку: движок (gradle/engine) и классы, которые нужны только образу
//   mise run gradle:native:build -- graal       собрать GraalVM из форка с патчами
//   mise run gradle:native:build -- classes     записать classes.txt: список классов для образа с учебных сборок на JVM
//   mise run gradle:native:build -- image [--quick] [--symbols]    собрать образ; --symbols — для perf, gdb и снимков кучи
//   mise run gradle:native:build -- programs [ключ] [--quick]    собрать программы, которые сборки запускали на JVM (компилятор Kotlin): все или одну, по началу имени её папки
//   mise run gradle:native:build -- check [--image]    какой class path берёт готовая программа, а какой нет; --image собирает пример и сверяет его вывод с JVM
//   mise run gradle:native:build -- pack        архив для выпуска: папка native, которая лежит рядом с jar движка
//   mise run gradle:native:build -- unpack архив    установка из такого архива и движка этой машины
//   mise run gradle:native:build -- save        записать правки клона GraalVM в patches/
//
// Патчи к самому Gradle лежат в gradle/engine/patches: образ и движок на JVM собираются из одних исходников.
#:include lib/Runner.cs
#:include build/Steps.cs
#:include build/Check.cs
#:include ../../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:build -- [graal|install|classes|image|pack|unpack архив|programs [ключ]|check|save] [--quick] [--symbols] [--image]", [], ["--quick", "--symbols", "--image"]);
    switch (options.Rest.FirstOrDefault() ?? "all")
    {
        case "all":
            Build.GraalVm();
            Build.Install();
            Build.NativeImage(false);
            break;
        case "graal": Build.GraalVm(); break;
        case "install": Build.Install(); break;
        case "classes": Build.TrainClasses(); break;
        case "image": Build.NativeImage(options.Has("--quick"), options.Has("--symbols")); break;
        case "pack": Build.Pack(); break;
        case "unpack" when options.Rest is [_, var archive]: Build.Unpack(Path.GetFullPath(archive)); break;
        case "programs": Build.Programs(options.Has("--quick"), options.Rest.ElementAtOrDefault(1) ?? ""); break;
        case "check": Build.Check(options.Has("--image")); break;
        case "save": Build.Save(); break;
        case var step: throw new Refusal($"нет шага {step}");
    }
});
