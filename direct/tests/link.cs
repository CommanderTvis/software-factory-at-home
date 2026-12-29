#!/usr/bin/env dotnet
// Прямая компоновка против штатной: одна программа собирается обоими способами, вывод, ошибки и код выхода сравниваются.
//   dotnet run --file direct/tests/link.cs [-- --ilc <папка ilc>]
#:property AllowUnsafeBlocks=true
#:property PublishAot=false
#:include ../lib/Direct.cs

using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var tools = args is ["--ilc", var given] ? Path.GetFullPath(given) : Direct.Tools;
    var work = Host.At("artifacts/direct/tests/link");
    Host.Delete(work);
    Directory.CreateDirectory(work);
    var library = Path.Combine(work, "libnative.a");
    Host.Run("clang++", ["-O2", "-fPIC", "-c", Host.At("direct/tests/link/native.cpp"), "-o", Path.Combine(work, "native.o")]);
    Host.Run("ar", ["rcs", library, Path.Combine(work, "native.o")]);

    int failures = 0, passed = 0;
    void Check(string name, bool good, string details = "")
    {
        if (good) passed++; else failures++;
        Console.WriteLine($"{(good ? "верно  " : "НЕВЕРНО")} {name}{(good ? "" : "\n" + details)}");
    }

    foreach (var (kind, properties) in new[] { ("workstation", Array.Empty<string>()), ("server", ["-p:ServerGarbageCollection=true"]), ("speed", ["-p:OptimizationPreference=Speed", "-p:IlcDehydrate=false"]) })
    {
        var stock = Publish(kind, "stock", ["-p:SfahDirect=false", .. properties]);
        var direct = Publish(kind, "direct", properties);
        foreach (var mode in new[] { "all", "unhandled", "null", "failfast", "overflow", "nativeabort", "exit" })
        {
            var (expected, actual) = (Text(Probe.Run(stock, [mode])), Text(Probe.Run(direct, [mode])));
            Check($"{kind} {mode}", expected == actual, $"--- штатная\n{expected}\n--- прямая\n{actual}");
        }
    }

    // Одинаковый вход даёт одинаковые байты при любом числе потоков и любом состоянии кеша.
    var project = Path.Combine(work, "workstation-direct");
    var native = Path.Combine(project, "obj/Release/net11.0/linux-x64/native");
    var rsp = Path.Combine(native, "link.ilc.rsp");
    var arguments = Path.Combine(native, "link.direct.args");
    var cache = Path.Combine(work, "cache");
    var first = Compile("one", arguments, ("SFAH_DIRECT_THREADS", "1"), ("SFAH_DIRECT_LINK_CACHE", "off"));
    Check("сборка в один поток без кеша", first.Good, first.Text);
    for (var i = 0; i < 5; i++)
    {
        var next = Compile($"many{i}", arguments, ("SFAH_DIRECT_THREADS", "8"), ("SFAH_DIRECT_LINK_CACHE", cache));
        Check($"те же байты в 8 потоков, раз {i + 1}", next.Good && File.ReadAllBytes(next.Path).AsSpan().SequenceEqual(File.ReadAllBytes(first.Path)), next.Text);
        // Кеш по очереди: пустой, целый, обрезанный, с испорченным байтом, пустой файл.
        foreach (var file in Directory.GetFiles(cache))
        {
            var bytes = File.ReadAllBytes(file);
            if (i == 1) File.WriteAllBytes(file, bytes[..(bytes.Length / 2)]);
            if (i == 2) { bytes[bytes.Length / 3] ^= 1; File.WriteAllBytes(file, bytes); }
            if (i == 3) File.WriteAllBytes(file, []);
        }
    }

    // То же при разметке графа и подготовке таблиц на всех ядрах. ILC_DIRECT_CHECK=1 задерживает поток там, где второй начал бы ту же работу.
    (string, string?)[] parallel = [("SFAH_DIRECT_JIT", "1"), ("ILC_DIRECT_GRAPH", "1"), ("SFAH_DIRECT_LINK_CACHE", cache)];
    var single = Compile("ordered", arguments, [.. parallel, ("SFAH_DIRECT_THREADS", "1"), ("ILC_DIRECT_GC", "0")]);
    Check("параллельная разметка, компоновка в один поток", single.Good, single.Text);
    for (var i = 0; i < 6; i++)
    {
        var (check, collections) = (i % 2, i / 2 % 2);
        var next = Compile($"parallel{i}", arguments, [.. parallel, ("ILC_DIRECT_CHECK", $"{check}"), ("ILC_DIRECT_GC", $"{collections}")]);
        Check($"те же байты при параллельной разметке, раз {i + 1}", next.Good && File.ReadAllBytes(next.Path).AsSpan().SequenceEqual(File.ReadAllBytes(single.Path)), next.Text);
    }

    // Память кончилась посреди сборки: компилятор возвращается к обычной сборке мусора, а не падает.
    var phases = Path.Combine(work, "poor.phases");
    File.Delete(phases);
    var poor = Compile("poor", arguments, [.. parallel, ("ILC_DIRECT_GC", "1000"), ("ILC_DIRECT_RESERVE", "1000000"), ("ILC_PHASES", phases)]);
    Check("те же байты, если свободной памяти не осталось", poor.Good && File.ReadAllText(phases).Contains("gc.gave.up") && File.ReadAllBytes(poor.Path).AsSpan().SequenceEqual(File.ReadAllBytes(single.Path)), poor.Text);

    // Чего не умеем, от того отказываемся: код выхода не ноль, программы нет, причина названа.
    foreach (var (name, line, expected) in new[]
    {
        ("неизвестный ключ", "-Wl,--wrap=malloc", "--wrap"), ("сценарий компоновщика", "-Wl,-T,script.ld", "-T"), ("разделяемая библиотека", "-shared", "-shared"),
        ("нет библиотеки", "-lnosuchlibrary", "nosuchlibrary"), ("нет файла", "/nonexistent/lib.a", "/nonexistent/lib.a"), ("символ дважды", Path.Combine(work, "native.o"), "определён дважды"),
    })
    {
        var changed = Path.Combine(work, "refused.args");
        File.WriteAllLines(changed, [.. File.ReadAllLines(arguments), line]);
        var refused = Compile("refused", changed, ("SFAH_DIRECT_LINK_CACHE", "off"));
        Check($"отказ: {name}", !refused.Good && refused.Text.Contains(expected) && !File.Exists(refused.Path) && !File.Exists(refused.Path + ".tmp"), refused.Text);
    }
    var without = Path.Combine(work, "missing.args");
    File.WriteAllLines(without, File.ReadAllLines(arguments).Where(line => !line.Contains("libnative.a")));
    var missing = Compile("refused", without, ("SFAH_DIRECT_LINK_CACHE", "off"));
    Check("отказ: символ не определён", !missing.Good && missing.Text.Contains("native_") && !File.Exists(missing.Path) && !File.Exists(missing.Path + ".tmp"), missing.Text);

    Console.WriteLine($"верно {passed}, неверно {failures}");
    if (failures > 0)
        throw new Refusal("прямая компоновка отличается от штатной");

    string Publish(string kind, string side, string[] properties)
    {
        // Одинаковый путь проекта: он попадает в стек вызовов через номера строк.
        var directory = Path.Combine(work, $"{kind}-{side}");
        Host.Copy(Host.At("direct/tests/link"), directory);
        File.Delete(Path.Combine(directory, "native.cpp"));
        Host.Run("dotnet", ["publish", directory, "-r", "linux-x64", "-c", "Release", .. Host.Frugal, "-v", "q", "-clp:ErrorsOnly", $"-p:NativeTestLibrary={library}",
            $"-p:AfterMicrosoftNETSdkTargets={Host.At("direct/build/DirectLink.targets")}", $"-p:SfahDirectTools={tools}/", "-o", Path.Combine(directory, "out"), .. properties]);
        return Path.Combine(directory, "out/link");
    }

    (bool Good, string Path, string Text) Compile(string name, string linkArguments, params (string, string?)[] environment)
    {
        var output = Path.Combine(work, name);
        File.Delete(output);
        var changed = output + ".rsp";
        File.WriteAllLines(changed, File.ReadAllLines(rsp).Select(line => line.StartsWith("-o:") ? $"-o:{output}" : line.StartsWith("--exportsfile:") ? $"--exportsfile:{output}.exports" : line));
        var answer = Probe.Run(Path.Combine(tools, "ilc"), ["@" + changed], project, environment: [("SFAH_DIRECT_LINK", linkArguments), .. environment]);
        return (answer.Code == 0 && File.Exists(output), output, answer.Text);
    }

    // Рекурсивный вызов Inner стоит в строке 80. Штатная сборка называет строку 82, закрывающую скобку: среда ищет адрес возврата как есть,
    // а у RyuJIT ровно с него начинается следующая запись. Это единственное место, где строке разрешено отличаться.
    static string Text(Answer answer) => Regex.Replace($"{answer.Text}\n--- код {answer.Code}", @"[^ ]*/(workstation|server|speed)-(stock|direct)/", "")
        .Replace("g__Inner|0_3(Int32) in Program.cs:line 82", "g__Inner|0_3(Int32) in Program.cs:line 80");
});
