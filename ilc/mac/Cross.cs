// Сборка для macOS на Linux: заглушки библиотек Apple и публикация. Подключается через #:include после Ilc.cs.
// SDK Apple не нужен и не скачивается: libSystem.tbd приходит с Zig, остальное — списки имён из stubs.txt.

internal static class MacTarget
{
    private static readonly string[] Frameworks = ["CoreFoundation", "CryptoKit", "Foundation", "GSS", "Network", "Security"];
    /// <summary>Библиотеки, которые называет MSBuild, но от которых среде ничего не нужно.</summary>
    private static readonly string[] Empty = ["icucore", "z"];

    /// <summary>Сборка выпускной программы: опубликованный компилятор, один объектный файл, наши заглушки вместо SDK.</summary>
    public static string[] Release => [$"-p:CustomAfterDirectoryBuildProps={Separate.Props}", "-p:MacStock=true"];

    public static bool CanRun => OperatingSystem.IsMacOS() || Separate.Launcher.Length > 0;

    /// <summary>Дальше сборки идут для macOS.</summary>
    public static void Use()
    {
        Ilc.Target = "osx-arm64";
        Separate.Props = Host.At("ilc/mac/Separate.props");
        // Проекты видят папку вместо SDK через переменную среды: так её не нужно называть в каждой команде.
        Environment.SetEnvironmentVariable("MacStubs", Stubs());
        // Библиотеке TypeLoader нужен пакет среды для macOS, его приносит восстановление любой программы.
        Ilc.Restore(Ilc.Prepare(Subject.Find("hello")), Subject.Find("hello"));
        if (!File.Exists(Host.At("artifacts/ilc/bin/separate/osx-arm64/System.Private.TypeLoader.dll")))
            Ilc.CompileTypeLoader(Ilc.Target);
        if (Probe.Run("aarch64-linux-gnu-gcc", ["--version"]).Code != 0 || Probe.Run("qemu-aarch64-static", ["--version"]).Code != 0)
        {
            Console.WriteLine("нет aarch64-linux-gnu-gcc или qemu-aarch64-static: программы не запускаются");
            return;
        }
        var loader = Host.At("artifacts/ilc/mac-loader");
        Host.Run("aarch64-linux-gnu-gcc", ["-O1", "-g", "-w", "-rdynamic", "-o", loader, Host.At("ilc/mac/loader.c"), "-Wl,--no-as-needed", "-lm"]);
        Separate.Launcher = ["qemu-aarch64-static", "-L", "/usr/aarch64-linux-gnu", loader];
        // Слежение за файлами настроек идёт через FSEvents, а их в загрузчике нет.
        Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
        // ICU в macOS своя, в загрузчике её нет: без этого программа, и выпускная тоже, останавливается на первом же числе в консоли.
        Environment.SetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1");
    }

    /// <summary>Время драйвера по его журналу, мс: чтение, основа из кеша, запись.</summary>
    public static string LinkTime(Published built) => built.Log.LastOrDefault(line => line.StartsWith("link total", StringComparison.Ordinal)) is { } line ? line.Split(' ')[2] : "";

    /// <summary>Папка вместо SDK.</summary>
    public static string Stubs()
    {
        var root = Host.At("artifacts/ilc/mac-stubs");
        var names = Host.At("ilc/mac/stubs.txt");
        var stamp = Path.Combine(root, "ready");
        var state = Host.Hash(Host.Root, [names, Host.At("ilc/mac/Cross.cs")]);
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state)
            return root;
        Host.Delete(root);
        Directory.CreateDirectory(Path.Combine(root, "usr/lib/swift"));
        // У Zig библиотека описана для arm64e: имена те же, а arm64 компоновщик иначе не найдёт.
        var system = Path.Combine(System.Text.RegularExpressions.Regex.Match(Host.Output("zig", "env"), "\\.lib_dir = \"(.*)\"").Groups[1].Value, "libc/darwin/libSystem.tbd");
        if (!File.Exists(system))
            throw new Refusal($"нет {system}: с Zig должна прийти libSystem.tbd");
        var text = File.ReadAllText(system).Replace("arm64e.x1-", "arm64-");
        foreach (var name in new[] { "System", "m", "dl", "c", "pthread" })
            File.WriteAllText(Path.Combine(root, $"usr/lib/lib{name}.tbd"), text);
        foreach (var line in File.ReadLines(names).Where(line => line.Length > 0 && line[0] != '#').Concat(Empty))
        {
            var words = line.Split(' ');
            var name = words[0];
            var framework = Frameworks.Contains(name);
            var file = Path.Combine(root, framework ? $"System/Library/Frameworks/{name}.framework/{name}.tbd" : name.StartsWith("swift", StringComparison.Ordinal) ? $"usr/lib/swift/lib{name}.tbd" : $"usr/lib/lib{name}.tbd");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var classes = words.Where(word => word.StartsWith("_OBJC_CLASS_$_", StringComparison.Ordinal)).ToArray();
            string List(IEnumerable<string> list) => $"[ {string.Join(", ", list.Select(word => $"'{word}'"))} ]";
            File.WriteAllText(file, $"""
                --- !tapi-tbd
                tbd-version:     4
                targets:         [ arm64-macos ]
                install-name:    '{(framework ? $"/System/Library/Frameworks/{name}.framework/Versions/A/{name}" : name.StartsWith("swift", StringComparison.Ordinal) ? $"/usr/lib/swift/lib{name}.dylib" : $"/usr/lib/lib{name}.dylib")}'
                exports:
                  - targets:         [ arm64-macos ]
                    symbols:         {List(words[1..].Except(classes))}
                    objc-classes:    {List(classes.Select(word => word["_OBJC_CLASS_$_".Length..]))}
                ...

                """);
        }
        File.WriteAllText(stamp, state);
        return root;
    }
}
