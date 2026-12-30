#!/usr/bin/env dotnet
// Собирает релизные архивы sfah в artifacts/release: mise run release. Zig и cargo-zigbuild задача берёт из mise.
//
// В архиве бинарник, воркеры под каждый SDK и лицензии. Повторная сборка того же коммита тем же инструментом
// на той же системе даёт те же байты.
#:include lib/Manifests.cs
#:include ../scripts/lib/Build.cs
#:include ../scripts/lib/Options.cs

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, $"""
        mise run release -- [ПАРАМЕТРЫ]

          --platform ИМЯ   {string.Join(", ", Platform.Names)}; можно повторить, по умолчанию все, что собираются здесь
          --dist ПАПКА     готовый artifacts/dist с воркерами в IL (SFAH_PRECOMPILE=0): они не собираются заново
          --native ПАПКА   программы в машинном коде, собранные на своих платформах: artifacts/native-files после build.cs -- native.
                           Без них C# в архиве работает на среде выполнения .NET
          --cross-native   кросс-скомпилировать программы в машинном коде (воркер и движок) для всех собираемых платформ на этой машине
          --label СЛОВО    что поставить в имена архивов вместо версии, например nightly
          --out ПАПКА      куда положить, по умолчанию artifacts/release
          --images ПАПКА   архивы образов Gradle с закладками (gradle:native:build -- pack): в выпуск идут файлы, в архив linux-x64 — закладки
          --images-url АДРЕС    откуда sfah скачает эти файлы
          --unguaranteed   собрать, даже если гарантии не подтверждены: в архиве пометка NOT-GUARANTEED.txt
        """, ["--platform", "--dist", "--native", "--images", "--images-url", "--label", "--out"], ["--unguaranteed", "--cross-native"]);
    var chosen = options.All("--platform");
    if (chosen.FirstOrDefault(name => !Platform.Names.Contains(name)) is { } unknown)
        throw new Refusal($"неизвестная платформа {unknown}, есть {string.Join(", ", Platform.Names)}");
    // Для macOS нужны системные фреймворки из Apple SDK, они есть только на macOS.
    string[] requested = chosen.Length > 0 ? chosen : Platform.Names;
    string[] skipped = OperatingSystem.IsMacOS() ? [] : [.. requested.Where(name => name.StartsWith("macos-", StringComparison.Ordinal))];
    if (chosen.Length > 0 && skipped.Length > 0)
        throw new Refusal($"на этой системе не собрать: {string.Join(", ", skipped)} (нужна macOS)");

    // Выпуск без подтверждённых гарантий не собирается: perf/README.md. Ошибка проверки печатается сама.
    var unguaranteed = options.Has("--unguaranteed");
    var guaranteed = Gate();
    if (!guaranteed && !unguaranteed)
        throw new Refusal("гарантии не подтверждены: см. выше. Для сборки без них: --unguaranteed");

    var label = options["--label"] ?? Manifests.Version;
    var time = Manifests.CommitTime();
    var dist = options["--dist"] is { } ready ? Path.GetFullPath(ready) : Build.Dist(release: true);
    var crossNative = options.Has("--cross-native");
    var native = options["--native"] is { } folder ? Path.GetFullPath(folder) : "";
    if (crossNative && native.Length > 0)
        throw new Refusal("--cross-native и --native нельзя задать вместе");
    if (crossNative)
    {
        string[] nativeRids = [.. requested.Except(skipped).Select(name => new Platform(name).Runtime)];
        Build.BuildNative(nativeRids, []);
        native = Host.At("artifacts/native-files");
    }
    if (native.Length > 0 && !Directory.Exists(native))
        throw new Refusal($"нет папки {native}");
    var target = Path.GetFullPath(options["--out"] ?? Host.At("artifacts/release"));
    Host.Delete(target);
    Directory.CreateDirectory(target);
    if (!guaranteed)
        File.WriteAllText(Path.Combine(target, "NOT-GUARANTEED.txt"), "Собрано без подтверждённых гарантий производительности: perf/guarantees.toml, mise run perf:report.\n");

    var sums = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var images = options["--images"] is { } from ? Directory.GetFiles(from, "sfah-gradle-native-*.tar.zst", SearchOption.AllDirectories) : [];
    if (options["--images"] is not null && (images.Length == 0 || options["--images-url"] is null))
        throw new Refusal("--images: в папке нет образов или не задан --images-url");
    foreach (var name in requested.Except(skipped))
    {
        var platform = new Platform(name);
        var archive = Path.Combine(target, Manifests.ArchiveName(label, name));
        var files = Contents.Of(platform, platform.Compile(), platform.Tracer(), dist, native, time);
        foreach (var image in images.Where(image => image.EndsWith($"-{name}.tar.zst", StringComparison.Ordinal)))
            if (Contents.Pin(files, image, options["--images-url"]!))
            {
                var copy = Path.Combine(target, Path.GetFileName(image));
                File.Copy(image, copy);
                sums[Path.GetFileName(copy)] = Manifests.Hash(copy);
            }
        if (platform.Windows)
            Archive.Zip(archive, $"sfah-{label}-{name}", files, time);
        else
            Archive.TarGz(archive, $"sfah-{label}-{name}", files, time);
        sums[Path.GetFileName(archive)] = Manifests.Hash(archive);
    }
    File.WriteAllText(Path.Combine(target, "SHA256SUMS"), string.Concat(sums.Select(s => $"{s.Value}  {s.Key}\n")));
    Manifests.Generate(target, Path.Combine(target, "manifests"), label, address: null, time);

    Console.WriteLine($"архивы: {target}");
    if (skipped.Length > 0)
        Console.WriteLine($"не собраны на этой системе: {string.Join(", ", skipped)} (нужна macOS)");
});

/// <summary>Платформа архива и то, чем её бинарник собирается на этой системе.</summary>
/// <summary>Проверка гарантий для этого кода: perf/report.cs --gate. Истина, если все гарантии подтверждены тремя базовыми машинами.</summary>
static bool Gate()
{
    try
    {
        Host.Run("dotnet", ["run", "--file", Host.At("perf/report.cs"), "--", "--gate"]);
        return true;
    }
    catch (Refusal)
    {
        return false;
    }
}

internal sealed class Platform
{
    public static readonly string[] Names = ["linux-x64", "linux-arm64", "macos-arm64", "macos-x64", "windows-x64", "windows-arm64"];

    public string Name { get; }
    public bool Windows => Name.StartsWith("windows-", StringComparison.Ordinal);

    /// <summary>Имя платформы в .NET.</summary>
    public string Runtime => Name.Replace("macos", "osx").Replace("windows", "win");

    /// <summary>Цель Rust. Linux собирается статически с musl: один бинарник на любой дистрибутив.</summary>
    public string Target { get; }

    /// <summary>Собирается через Zig: он приносит системные библиотеки чужой платформы.</summary>
    public bool Zig { get; }

    public Platform(string name)
    {
        Name = name;
        var processor = name.EndsWith("x64", StringComparison.Ordinal) ? "x86_64" : "aarch64";
        (Target, Zig) = name switch
        {
            "macos-arm64" => ("aarch64-apple-darwin", false),
            "macos-x64" => ("x86_64-apple-darwin", false),
            _ when !Windows => ($"{processor}-unknown-linux-musl", true),
            _ when OperatingSystem.IsWindows() => ($"{processor}-pc-windows-msvc", false),
            "windows-x64" => ("x86_64-pc-windows-gnu", true),
            _ => ("aarch64-pc-windows-gnullvm", true),
        };
    }

    /// <summary>Собирает бинарник без путей этой машины и возвращает его файл.</summary>
    public string Compile()
    {
        Run("rustup", ["target", "add", Target]);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var home = Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } custom ? custom : Path.Combine(user, ".cargo");
        List<string> flags = [$"--remap-path-prefix={Host.Root}=/sfah", $"--remap-path-prefix={home}=/cargo"];
        if (Target.EndsWith("msvc", StringComparison.Ordinal))
            flags.Add("-Ctarget-feature=+crt-static"); // иначе нужен Visual C++ Redistributable
        var directory = Host.At("artifacts/release-target");
        string[] build = ["--release", "--locked", "--target", Target];
        (string, string)[] environment = [("CARGO_ENCODED_RUSTFLAGS", string.Join('\x1f', flags)), ("CARGO_TARGET_DIR", directory)];
        if (Zig)
            Run("cargo-zigbuild", ["zigbuild", .. build], environment);
        else
            Run("cargo", ["build", .. build], environment);
        return Path.Combine(directory, Target, "release", Windows ? "sfah.exe" : "sfah");
    }

    /// <summary>
    /// Слежка за файлами сборки для этой платформы, null: там её нет. Её загружают программы самого пользователя, поэтому для Linux она
    /// собирается с glibc, и с самой старой из тех, на которых работает .NET.
    /// </summary>
    public string? Tracer()
    {
        if (Name.StartsWith("macos-", StringComparison.Ordinal))
            return Build.Tracer();
        if (Windows)
            return null;
        var target = Target.Replace("-musl", "-gnu");
        Run("rustup", ["target", "add", target]);
        var directory = Host.At("artifacts/release-target/trace");
        Run("cargo-zigbuild", ["zigbuild", "--release", "--locked", "--manifest-path", Host.At("engine/trace/Cargo.toml"), "--target", target + ".2.27"],
            [("CARGO_ENCODED_RUSTFLAGS", $"--remap-path-prefix={Host.Root}=/sfah"), ("CARGO_TARGET_DIR", directory)]);
        return Path.Combine(directory, target, "release", "libsfah_trace.so");
    }

    private static void Run(string program, string[] arguments, (string, string)[]? environment = null)
    {
        Console.WriteLine($"+ {program} {string.Join(' ', arguments)}");
        Host.Run(program, arguments, environment);
    }
}

/// <summary>Файлы архива: путь внутри него и содержимое.</summary>
internal static class Contents
{
    /// <summary>Сборки Roslyn с нашими изменениями. Воркер грузит их вместо сборок из SDK.</summary>
    private static readonly string[] Patched = ["Microsoft.CodeAnalysis.CSharp.dll", "Microsoft.CodeAnalysis.dll"];

    /// <summary>Закладка образа Gradle рядом с jar его версии. Образ годится только к jar, из которых собран.</summary>
    /// <returns>false, если образ к этим jar не подходит: выпуск выходит без него, и Gradle работает на JVM.</returns>
    public static bool Pin(Dictionary<string, byte[]> files, string image, string address)
    {
        var version = Path.GetFileName(image)["sfah-gradle-native-".Length..].Split('-')[0];
        var pin = File.ReadAllText(image + ".pin").Trim();
        var folder = $"libexec/sfah/gradle/{version}";
        var own = files.TryGetValue($"{folder}/id", out var id) ? Encoding.UTF8.GetString(id).Trim() : "нет";
        if (pin.Split(' ')[0] != own)
        {
            Console.Error.WriteLine($"::warning::образ Gradle {version} собран из jar {pin.Split(' ')[0]}, а в выпуске {own}: сборка движка не повторяется или исходники другие. Выпуск выходит без этого образа");
            return false;
        }
        files[$"{folder}/native.pin"] = Encoding.UTF8.GetBytes($"{pin} {address.TrimEnd('/')}/{Path.GetFileName(image)}\n");
        return true;
    }

    public static Dictionary<string, byte[]> Of(Platform platform, string binary, string? tracer, string dist, string native, DateTimeOffset time)
    {
        var executable = File.ReadAllBytes(binary);
        if (platform.Windows)
            SetLinkTime(executable, time);
        var files = new Dictionary<string, byte[]> { [$"bin/{Path.GetFileName(binary)}"] = executable };
        var libexec = Path.Combine(dist, "libexec");
        foreach (var file in Host.Files(libexec).Where(file => Path.GetExtension(file) != ".pdb" && !Path.GetFileName(file).StartsWith("libsfah_trace.", StringComparison.Ordinal)))
            files[Host.Slashes(Path.GetRelativePath(dist, file))] = File.ReadAllBytes(file);
        // Машинный код у каждой платформы свой.
        foreach (var worker in Directory.GetDirectories(Path.Combine(libexec, "sfah", "workers"), "roslyn-*"))
        {
            var compiled = Build.Precompiled(worker, platform.Runtime);
            foreach (var file in Host.Files(compiled).Where(file => Path.GetExtension(file) != ".pdb"))
                files[$"{Host.Slashes(Path.GetRelativePath(dist, worker))}/{Host.Slashes(Path.GetRelativePath(compiled, file))}"] = File.ReadAllBytes(file);
            var programs = Path.Combine(native, platform.Runtime, Path.GetFileName(worker));
            if (native.Length == 0 || !Directory.Exists(programs))
                continue;
            foreach (var file in Host.Files(programs))
                files[$"{Host.Slashes(Path.GetRelativePath(dist, worker))}/{Host.Slashes(Path.GetRelativePath(programs, file))}"] = File.ReadAllBytes(file);
            AddDotnetLicenses(files);
        }
        string[] workers = [.. files.Keys.Where(name => name.EndsWith("/sfah-worker-roslyn.dll", StringComparison.Ordinal)).Select(name => name[..name.LastIndexOf('/')])];
        if (workers.Length == 0)
            throw new Refusal($"в {libexec} нет воркеров");
        foreach (var worker in tracer is null ? [] : workers)
            files[$"{worker}/{Path.GetFileName(tracer)}"] = File.ReadAllBytes(tracer!);
        string[] modified = [.. workers.SelectMany(worker => Patched.Select(name => $"{worker}/{name}")).Order(StringComparer.Ordinal)];
        if (modified.Where(name => !files.ContainsKey(name)).ToList() is { Count: > 0 } missing)
            throw new Refusal($"нет изменённых сборок Roslyn: {string.Join(", ", missing)}");
        AddRoslynLicenses(files, modified);
        AddKotlinLicenses(files);
        AddRuntimeLicenses(files, platform);
        files["licenses/rust-crates.txt"] = Encoding.UTF8.GetBytes(CrateLicenses(platform.Target));
        foreach (var file in Directory.GetFiles(Host.Root, "LICENSE*").Append(Host.At("NOTICE")))
            files[Path.GetFileName(file)] = File.ReadAllBytes(file);
        var sdks = workers.Select(worker => worker[(worker.LastIndexOf("roslyn-", StringComparison.Ordinal) + 7)..]).Order(StringComparer.Ordinal);
        files["README.txt"] = Encoding.UTF8.GetBytes(
            $"sfah {Manifests.Version}, {platform.Name}\n\n"
            + $"Для C# нужен .NET SDK {string.Join(" или ", sdks)}. Для Kotlin нужен JDK 21 или новее, лучше 25"
            + (platform.Windows ? "; на Windows проекты Kotlin проверяет сама Gradle.\n" : ".\n")
            + "Папки bin и libexec должны лежать рядом, как здесь. Дальше: bin/sfah check в папке с C# или со сборкой Gradle.\n"
            + "Перед обновлением остановите демон: sfah stop.\n");
        return files;
    }

    /// <summary>Время компоновки в заголовке PE — единственное, чем отличаются две сборки для Windows.</summary>
    private static void SetLinkTime(byte[] executable, DateTimeOffset time)
    {
        var header = BinaryPrimitives.ReadInt32LittleEndian(executable.AsSpan(0x3C));
        if (!executable.AsSpan(header, 4).SequenceEqual("PE\0\0"u8))
            throw new Refusal("бинарник для Windows не похож на PE");
        BinaryPrimitives.WriteUInt32LittleEndian(executable.AsSpan(header + 8), (uint)time.ToUnixTimeSeconds());
    }

    /// <summary>Лицензия Roslyn, пометка об изменениях и сами изменения.</summary>
    private static void AddRoslynLicenses(Dictionary<string, byte[]> files, string[] modified)
    {
        var notice = new StringBuilder(
            "Roslyn (компилятор C#), https://github.com/dotnet/roslyn, лицензия MIT: LICENSE.txt.\n\n"
            + "sfah изменяет Roslyn. Изменения лежат в patches/<версия SDK>/ и накладываются на исходники коммитов\n"
            + "github.com/dotnet/dotnet, из которых собраны эти SDK:\n\n");
        files["licenses/roslyn/LICENSE.txt"] = File.ReadAllBytes(Host.At("packaging/roslyn/LICENSE.txt"));
        foreach (var (sdk, commit) in Build.Versions())
        {
            notice.Append($"  SDK {sdk}: коммит {commit}\n");
            foreach (var patch in Build.Patches(sdk))
                files[$"licenses/roslyn/patches/{sdk}/{Path.GetFileName(patch)}"] = File.ReadAllBytes(patch);
        }
        notice.Append($"\nИзменённые сборки: {string.Join(", ", modified)}\n");
        files["licenses/roslyn/NOTICE.txt"] = Encoding.UTF8.GetBytes(notice.ToString());
    }

    /// <summary>В программы NativeAOT скомпилированы .NET, MSBuild, NuGet, анализаторы и задачи из SDK. Условия у них общие, их даёт сам дистрибутив .NET.</summary>
    private static void AddDotnetLicenses(Dictionary<string, byte[]> files)
    {
        var dotnet = Build.DotnetDirectory;
        foreach (var name in new[] { "LICENSE.txt", "ThirdPartyNotices.txt" })
            files[$"licenses/dotnet/{name}"] = File.ReadAllBytes(Path.Combine(dotnet, name));
    }

    /// <summary>Воркер Kotlin и две библиотеки рядом с ним. Компилятора Kotlin в архиве нет, его берут из кэша Gradle.</summary>
    private static void AddKotlinLicenses(Dictionary<string, byte[]> files)
    {
        string[] jars = [.. files.Keys.Where(name => name.Contains("/workers/kotlin/", StringComparison.Ordinal) && name.EndsWith(".jar", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        if (!jars.Any(name => name.EndsWith("/sfah-worker-kotlin.jar", StringComparison.Ordinal)))
            throw new Refusal("в сборке нет воркера Kotlin");
        files["licenses/kotlin/LICENSE.txt"] = File.ReadAllBytes(Path.Combine(RustDocuments(), "licenses", "Apache-2.0.txt"));
        files["licenses/kotlin/NOTICE.txt"] = Encoding.UTF8.GetBytes(
            "Kotlin, https://github.com/JetBrains/kotlin, лицензия Apache-2.0: LICENSE.txt. Файлы взяты из Maven Central без изменений:\n"
            + string.Concat(jars.Where(name => Path.GetFileName(name).StartsWith("kotlin-", StringComparison.Ordinal)).Select(name => $"  {name}\n")));
    }

    /// <summary>Стандартная библиотека Rust и то, что вместе с ней статически попадает в бинарник.</summary>
    private static void AddRuntimeLicenses(Dictionary<string, byte[]> files, Platform platform)
    {
        var rust = RustDocuments();
        Add("rust-std/COPYRIGHT-library.html", Path.Combine(rust, "COPYRIGHT-library.html"));
        Add("rust-std/LICENSE-MIT.txt", Path.Combine(rust, "licenses", "MIT.txt"));
        Add("rust-std/LICENSE-APACHE.txt", Path.Combine(rust, "licenses", "Apache-2.0.txt"));
        if (!platform.Zig)
            return;
        // Строка вида: .lib_dir = "/путь/lib",
        var library = Regex.Match(Host.Output("zig", "env"), "\\.lib_dir = \"(.*)\"").Groups[1].Value.Replace(@"\\", @"\");
        Add("zig/LICENSE.txt", Path.Combine(library, "..", "LICENSE")); // compiler-rt
        if (platform.Windows)
            Add("mingw-w64/COPYING.txt", Path.Combine(library, "libc", "mingw", "COPYING"));
        else
            Add("musl/COPYRIGHT.txt", Path.Combine(library, "libc", "musl", "COPYRIGHT"));
        if (platform.Target.EndsWith("gnullvm", StringComparison.Ordinal))
            Add("llvm-libunwind/LICENSE.txt", Path.Combine(library, "libunwind", "LICENSE.TXT"));

        void Add(string name, string file) => files[$"licenses/{name}"] = File.ReadAllBytes(file);
    }

    private static string RustDocuments() => Path.Combine(Host.Output("rustc", "--print", "sysroot").Trim(), "share", "doc", "rust");

    /// <summary>Список и тексты лицензий крейтов, чей код попадает в бинарник этой платформы.</summary>
    private static string CrateLicenses(string target)
    {
        var linked = Host.Output("cargo", "tree", "--locked", "--target", target, "-e", "normal,no-proc-macro", "--prefix", "none", "-f", "{p}")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(' ')).Select(parts => $"{parts[0]} {parts[1].Trim()}").ToHashSet();
        using var metadata = JsonDocument.Parse(Host.Output("cargo", "metadata", "--locked", "--format-version", "1"));
        var summary = new StringBuilder();
        var texts = new StringBuilder();
        var packages = metadata.RootElement.GetProperty("packages").EnumerateArray()
            .Select(p => (Name: p.GetProperty("name").GetString()!, Version: p.GetProperty("version").GetString()!, Package: p))
            .Where(p => p.Name != "sfah" && linked.Contains($"{p.Name} v{p.Version}"))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Version, StringComparer.Ordinal);
        foreach (var (name, version, package) in packages)
        {
            var expression = package.GetProperty("license").GetString() is { Length: > 0 } license ? license : "см. файл лицензии";
            string[] prefixes = ["license", "licence", "copying", "notice", "unlicense"];
            string[] files = [.. Directory.GetFiles(Path.GetDirectoryName(package.GetProperty("manifest_path").GetString()!)!)
                .Where(file => prefixes.Any(prefix => Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.Ordinal)];
            summary.Append($"{name} {version}: {expression}");
            if (files.Length == 0)
            {
                if (!expression.Contains("Apache-2.0", StringComparison.Ordinal))
                    throw new Refusal($"у крейта {name} {version} нет файла лицензии ({expression})");
                summary.Append(" (файла лицензии в пакете нет, используется по Apache-2.0)");
                files = [Path.Combine(RustDocuments(), "licenses", "Apache-2.0.txt")];
            }
            summary.Append('\n');
            var line = new string('=', 80);
            foreach (var file in files)
                texts.Append($"\n{line}\n{name} {version}: {Path.GetFileName(file)}\n{line}\n\n{Text(file)}");
        }
        return $"Крейты Rust, код которых входит в бинарник sfah, и их лицензии.\n\n{summary}{texts}";
    }

    /// <summary>Текст с LF. ReplaceLineEndings не годится: заменил бы и другие разделители строк Unicode.</summary>
    private static string Text(string file) => Encoding.UTF8.GetString(File.ReadAllBytes(file)).Replace("\r\n", "\n").Replace('\r', '\n');
}
