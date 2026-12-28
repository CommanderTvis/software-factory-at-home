#!/usr/bin/env dotnet
// Собирает Gradle для образа: патчи к исходникам, классы, установку с одним загрузчиком классов и сам образ.
//
//   mise run gradle:native:build                все шаги
//   mise run gradle:native:build -- flat        только установку, которая работает на JVM с одним загрузчиком
//   mise run gradle:native:build -- graal       собрать GraalVM из форка с патчами
//   mise run gradle:native:build -- classes     снять список классов для образа с учебных сборок на JVM
//   mise run gradle:native:build -- image [--quick]    собрать образ
//   mise run gradle:native:build -- programs [--quick]    собрать программы, которые сборки запускали на JVM (компилятор Kotlin)
//   mise run gradle:native:build -- save        записать правки рабочей папки в patches/
//
// Исходники с патчами лежат в рабочей папке patched/gradle: правка там пропадёт, если не станет патчем.
#:include lib/Runner.cs
#:include build/Steps.cs
#:include ../../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:build -- [graal|flat|classes|image|programs|save] [--quick]", [], ["--quick"]);
    switch (options.Rest.FirstOrDefault() ?? "all")
    {
        case "all":
            Build.GraalVm();
            Build.Flat();
            Build.TrainClasses();
            Build.NativeImage(false);
            break;
        case "graal": Build.GraalVm(); break;
        case "flat": Build.Flat(); break;
        case "classes": Build.TrainClasses(); break;
        case "image": Build.NativeImage(options.Has("--quick")); break;
        case "programs": Build.Programs(options.Has("--quick")); break;
        case "save": Build.Save(); break;
        case var step: throw new Refusal($"нет шага {step}");
    }
});
