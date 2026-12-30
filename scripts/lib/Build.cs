// Цепочка сборки: исходники Roslyn, Roslyn с патчами, воркеры, artifacts/dist. Команды даёт scripts/build.cs, выпуск берёт её отсюда же.
// Готовое не собирается заново, пока те же исходники, патчи, правила сборки, сама эта программа и то, что она собрала.
#:include Host.cs
#:include KotlinWorker.cs
#:include MavenHook.cs
#:include Packages.cs
#:include Precompile.cs

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

internal static class Build
{
    private sealed record Sdk(string Version, string Commit)
    {
        public string Framework => $"net{Version.Split('.')[0]}.0";
    }

    /// <summary>Из dotnet/dotnet берутся только компиляторы, их зависимости и файлы сборки.</summary>
    private static readonly string[] Sparse = ["src/roslyn/eng", "src/roslyn/src/Compilers", "src/roslyn/src/Dependencies"];

    /// <summary>Меняется вместе с программой сборки и с .NET, который собирает.</summary>
    private static readonly string Rules = $"{Environment.Version} {Host.Hash(Host.Root, [Host.At("scripts/lib/Build.cs"), Host.At("scripts/lib/Host.cs")])}";

    /// <summary>Roslyn вписывает пути исходников в сообщения о своих сбоях. Без замены сборка зависела бы от места репозитория.</summary>
    private static readonly string PathMap = $"-p:PathMap={Host.Root}{Path.DirectorySeparatorChar}=/sfah/";

    /// <summary>Все целевые платформы NativeAOT, поддерживаемые кросс-компиляцией с macOS.</summary>
    public static readonly string[] AllNativeRids = ["osx-arm64", "osx-x64", "linux-x64", "linux-arm64", "win-x64", "win-arm64"];

    /// <summary>Шаг цепочки. Без перечисленных SDK — для всех поддерживаемых.</summary>
    public static void Step(string step, IReadOnlyList<string> arguments)
    {
        var rids = new List<string>();
        var versions = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (step == "native" && arguments[i] == "--rid")
            {
                if (i + 1 >= arguments.Count)
                    throw new Refusal("у --rid нет значения");
                rids.Add(arguments[++i]);
                continue;
            }
            if (step == "native" && arguments[i].StartsWith("--rid=", StringComparison.Ordinal))
            {
                rids.Add(arguments[i]["--rid=".Length..]);
                continue;
            }
            versions.Add(arguments[i]);
        }

        var known = Sdks();
        if (versions.FirstOrDefault(v => known.All(sdk => sdk.Version != v)) is { } unknown)
            throw new Refusal($"SDK {unknown} нет в roslyn/versions.txt");
        var sdks = known.Where(sdk => versions.Count == 0 || versions.Contains(sdk.Version)).ToList();
        switch (step)
        {
            case "fetch":
                sdks.ForEach(Fetch);
                break;
            case "roslyn":
                sdks.ForEach(Roslyn);
                break;
            case "worker":
                sdks.ForEach(sdk => Worker(sdk, release: false));
                break;
            case "native":
                BuildNative(rids, versions);
                break;
            case "kotlin" when versions.Count == 0:
                Kotlin();
                break;
            case "gradle" when versions.Count == 0:
                GradleOverlays(release: false);
                break;
            case "dist" when versions.Count == 0:
                Dist(release: false);
                break;
            default:
                throw new Refusal("нужно: fetch [SDK...], roslyn [SDK...], worker [SDK...], native [--rid RID...] [SDK...], kotlin, gradle или dist");
        }
    }

    /// <summary>
    /// Собирает NativeAOT воркер и движок для перечисленных RID (по умолчанию для текущей машины; <c>all</c> — все доступные на этом хосте)
    /// и раскладывает их в <c>artifacts/native-files/&lt;rid&gt;/roslyn-&lt;SDK&gt;</c>.
    /// </summary>
    public static void BuildNative(IReadOnlyList<string> requestedRids, IReadOnlyList<string> versions)
    {
        var known = Sdks();
        var sdks = known.Where(sdk => versions.Count == 0 || versions.Contains(sdk.Version)).ToList();
        string[] hostAll = OperatingSystem.IsMacOS() ? AllNativeRids : [.. AllNativeRids.Where(rid => !rid.StartsWith("osx-", StringComparison.Ordinal))];
        string[] targets = requestedRids.Count == 0
            ? [Precompile.Here]
            : [.. requestedRids.SelectMany(rid => rid == "all" ? hostAll : [rid]).Distinct(StringComparer.Ordinal)];
        foreach (var rid in targets)
        {
            if (!AllNativeRids.Contains(rid))
                throw new Refusal($"неизвестный RID {rid}, есть: {string.Join(", ", AllNativeRids)} или all");
            if (!CanCompileNative(rid))
                throw new Refusal($"на системе {Precompile.Here} не собрать NativeAOT для {rid}: для macOS нужны инструменты Xcode на macOS, для кросс-сборки Linux/Windows — zig");
        }
        foreach (var sdk in sdks)
        {
            Worker(sdk, release: false);
            foreach (var rid in targets)
                Host.Mirror(NativeFiles(sdk, rid), Host.At($"artifacts/native-files/{rid}/{Path.GetFileName(WorkerDirectory(sdk))}"));
        }
    }

    /// <summary>
    /// Готовый к запуску sfah: bin/sfah, воркеры в libexec/sfah/workers и приёмник событий публикации. Для выпуска — без отладочных файлов и путей
    /// этой машины и с IL вместо машинного кода: он у каждой платформы свой, его делает <see cref="Precompiled"/>.
    /// </summary>
    public static string Dist(bool release)
    {
        if (release && !KotlinWorker.HasJdk)
            throw new Refusal("архивы на Windows arm64 не собираются: для них нужен JDK, которого там нет");
        Host.EmptyTrash();
        Host.Run("cargo", ["build", "--release"]);
        var tracer = Tracer();
        var sdks = Sdks();
        sdks.ForEach(sdk => Worker(sdk, release));
        if (!release)
            Compared();
        Kotlin();
        if (KotlinWorker.HasJdk)
            Maven();
        else
            Console.WriteLine("на Windows arm64 нет JDK для сборки: воркера Kotlin и загрузчика Gradle в результате не будет, на Windows они и не работают");
        var dist = Host.At("artifacts/dist");
        var machine = !release && Environment.GetEnvironmentVariable("SFAH_PRECOMPILE") != "0";
        var files = new Dictionary<string, string> { [$"bin/sfah{Host.Exe}"] = Host.At($"target/release/sfah{Host.Exe}") };
        foreach (var worker in sdks.Select(WorkerDirectory).Select(worker => machine ? Precompiled(worker, Precompile.Here) : worker).Append(KotlinDirectory).Concat(KotlinWorker.HasJdk ? [MavenDirectory] : []))
        {
            foreach (var file in Host.Files(worker))
                files[$"libexec/sfah/workers/{Path.GetFileName(worker)}/{Path.GetRelativePath(worker, file)}"] = file;
        }
        foreach (var worker in tracer is null ? [] : sdks.Select(WorkerDirectory))
            files[$"libexec/sfah/workers/{Path.GetFileName(worker)}/{TracerName}"] = tracer!;
        if (machine && CanCompileNative(Precompile.Here))
        {
            foreach (var sdk in sdks)
                foreach (var (name, file) in NativeFiles(sdk, Precompile.Here))
                    files[$"libexec/sfah/workers/{Path.GetFileName(WorkerDirectory(sdk))}/{name}"] = file;
        }
        foreach (var overlay in GradleOverlays(release))
        {
            foreach (var file in Host.Files(overlay))
                files[$"libexec/sfah/gradle/{Path.GetFileName(overlay)}/{Path.GetFileName(file)}"] = file;
        }
        // Приёмник событий публикации и запуск генераторов без остальной компиляции.
        foreach (var name in new[] { "Logger", "Front" })
        {
            Host.Run("dotnet", ["build", Host.At($"publish/{name.ToLowerInvariant()}"), "-c", "Release", "-v", "q", .. Host.Frugal]);
            files[$"libexec/sfah/publish/Sfah.Publish.{name}.dll"] = Host.At($"artifacts/publish/logger/Sfah.Publish.{name}.dll");
        }
        Host.Mirror(files, dist);
        Console.WriteLine($"готово: {Path.Combine(dist, "bin", "sfah" + Host.Exe)}");
        return dist;
    }

    /// <summary>Воркер в машинном коде платформы (linux-x64, osx-arm64, osx-x64, win-x64): artifacts/precompiled/{платформа}/{имя папки воркера}.</summary>
    public static string Precompiled(string worker, string platform)
    {
        var name = Path.GetFileName(worker);
        var target = Host.At($"artifacts/precompiled/{platform}/{name}");
        Once($"машинный код {platform}, {name}", $"precompiled-{platform}-{name}", $"{Precompile.State} {Host.Hash(worker, Host.Files(worker))}", target,
            () => Precompile.Run(worker, target, platform));
        return target;
    }

    private static string ExeFor(string rid) => rid.StartsWith("win-", StringComparison.Ordinal) ? ".exe" : "";

    /// <summary>Воркер и движок в машинном коде под целевой RID: путь в папке воркера и готовый файл.</summary>
    private static Dictionary<string, string> NativeFiles(Sdk sdk, string rid)
    {
        var exe = ExeFor(rid);
        var workerName = "sfah-worker-native" + exe;
        return new()
        {
            [workerName] = Path.Combine(Native(sdk, rid), workerName),
            [$"engine/{sdk.Version}/MSBuild{exe}"] = Path.Combine(NativeEngine(sdk, rid), "MSBuild" + exe),
        };
    }

    private static bool NeedsCrossTargets(string rid) =>
        (rid != Precompile.Here || Environment.GetEnvironmentVariable("SFAH_CROSS") == "force")
        && !(OperatingSystem.IsMacOS() && rid.StartsWith("osx-", StringComparison.Ordinal));

    /// <summary>
    /// Проверяет наличие компоновщика для целевого RID. <c>SFAH_NATIVE_BUILD=0</c> пропускает шаг.
    /// Для macOS (arm64 и x64) нужны инструменты Xcode на macOS; для чужих Linux и Windows используется <c>sfah</c> + <c>zig</c>.
    /// </summary>
    private static bool CanCompileNative(string rid)
    {
        if (Environment.GetEnvironmentVariable("SFAH_NATIVE_BUILD") == "0")
            return false;
        if (rid.StartsWith("osx-", StringComparison.Ordinal))
        {
            if (OperatingSystem.IsMacOS() && Probe("xcode-select", "-p") is not null)
                return true;
            if (rid == Precompile.Here)
                Console.WriteLine("нет инструментов Xcode: воркер остаётся на среде выполнения .NET");
            return false;
        }
        if (NeedsCrossTargets(rid))
            return HasZig();
        if (OperatingSystem.IsWindows() ? HasMsvc()
            : OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Any(folder => File.Exists(Path.Combine(folder, "clang")) || File.Exists(Path.Combine(folder, "gcc"))))
            return true;
        Console.WriteLine(OperatingSystem.IsWindows()
            ? $"нет компоновщика (инструменты C++ из Visual Studio для {RuntimeInformation.OSArchitecture}): воркер остаётся на среде выполнения .NET"
            : "нет компоновщика (gcc, clang или инструменты Xcode): воркер остаётся на среде выполнения .NET");
        return false;

        // Компоновщик ILC находит сам, через vswhere и с этим же компонентом (Microsoft.NETCore.Native.Windows.targets).
        static bool HasMsvc()
        {
            var vswhere = Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "", "Microsoft Visual Studio", "Installer", "vswhere.exe");
            var tools = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "ARM64" : "x86.x64";
            return File.Exists(vswhere)
                && Probe(vswhere, "-latest", "-prerelease", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools." + tools, "-property", "installationPath") is { Length: > 0 };
        }

        static bool HasZig()
        {
            var exe = OperatingSystem.IsWindows() ? "zig.exe" : "zig";
            if (Environment.GetEnvironmentVariable("SFAH_ZIG") is { Length: > 0 } custom && File.Exists(custom))
                return true;
            if ((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(folder => File.Exists(Path.Combine(folder, exe))))
                return true;
            var miseData = Environment.GetEnvironmentVariable("MISE_DATA_DIR") is { Length: > 0 } d ? d
                : Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg ? Path.Combine(xdg, "mise")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "mise");
            var installs = Path.Combine(miseData, "installs", "zig");
            return Directory.Exists(installs) && Directory.GetDirectories(installs).Any(v => File.Exists(Path.Combine(v, "bin", exe)) || File.Exists(Path.Combine(v, exe)));
        }

        // Вывод программы или null, если она не удалась.
        static string? Probe(string program, params string[] arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
    }

    private static string? cachedCrossTargets;

    /// <summary>Готовит `sfah-cross.targets` и подмены компоновщика через `sfah cross-targets`, при необходимости собирая `sfah`.</summary>
    private static string CrossTargets()
    {
        if (cachedCrossTargets is not null)
            return cachedCrossTargets;
        var sfah = Host.At($"target/release/sfah{Host.Exe}");
        if (!File.Exists(sfah))
        {
            var dist = Host.At($"artifacts/dist/bin/sfah{Host.Exe}");
            if (File.Exists(dist))
                sfah = dist;
            else
                Host.Run("cargo", ["build", "--release"]);
        }
        cachedCrossTargets = Host.Output(sfah, "cross-targets").Trim();
        return cachedCrossTargets;
    }

    private static (string[] Args, string State) CrossPublish(string rid)
    {
        if (!NeedsCrossTargets(rid))
            return ([], $"native-{rid}");
        var targets = CrossTargets();
        List<string> args = [$"-p:CustomAfterMicrosoftCommonTargets={Host.Slashes(targets)}"];
        if (rid == Precompile.Here)
            args.Add("-p:SfahCross=force");
        var crossHash = Host.Hash(Host.Root, Host.Sources(Host.At("src/cross")));
        return ([.. args], $"cross-{rid}-{crossHash}");
    }

    /// <summary>
    /// Воркер, скомпилированный NativeAOT вместе с анализаторами и генераторами самого SDK и его пакетов для прежних .NET:
    /// artifacts/native/{версия} (или artifacts/native/{rid}/{версия} при кросс-сборке).
    /// </summary>
    private static string Native(Sdk sdk, string rid)
    {
        var isHere = rid == Precompile.Here && !NeedsCrossTargets(rid);
        var suffix = isHere ? sdk.Version : $"{rid}-{sdk.Version}";
        var target = isHere ? Host.At($"artifacts/native/{sdk.Version}") : Host.At($"artifacts/native/{rid}/{sdk.Version}");
        var worker = WorkerDirectory(sdk);
        var (crossArgs, crossState) = CrossPublish(rid);
        var state = $"{Host.Hash(worker, Host.Files(worker))} {Host.Hash(Host.Root, [.. Host.Sources(Host.At("worker/native")), .. Host.Sources(Host.At("worker/known"))])} {Packages.State} {crossState} {Rules}";
        var exe = ExeFor(rid);
        var workerName = "sfah-worker-native" + exe;
        Once($"воркер в машинном коде для SDK {sdk.Version} ({rid})", $"native-{suffix}", state, target, () =>
        {
            var targetSdk = rid == Precompile.Here ? SdkDirectory(sdk) : Packages.TargetSdk(sdk.Version, rid);
            var known = Host.At($"artifacts/obj/known-{suffix}");
            var output = Host.At($"artifacts/obj/native-{suffix}-out");
            Host.Delete(output);
            Tool("worker/known");
            Host.Run("dotnet", [Host.At("artifacts/known/known.dll"), targetSdk, worker, known, .. Packages.Analyzers(targetSdk)]);
            Host.Run("dotnet",
            [
                "publish", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At("worker/native/Sfah.Worker.Native.csproj"), "-r", rid,
                $"-p:WorkerFramework={sdk.Framework}", $"-p:WorkerSdk={sdk.Version}", $"-p:MSBuildDir={Host.Slashes(targetSdk)}",
                $"-p:WorkerDir={Host.Slashes(worker)}", $"-p:KnownDir={Host.Slashes(known)}",
                $"-p:BaseIntermediateOutputPath={Host.At($"artifacts/obj/native-{suffix}")}/", .. crossArgs, "-o", output,
            ]);
            Directory.CreateDirectory(target);
            File.Move(Path.Combine(output, workerName), Path.Combine(target, workerName));
        });
        return target;
    }

    /// <summary>
    /// Движок сборки, скомпилированный NativeAOT вместе с MSBuild и задачами самого SDK: artifacts/native-engine/{версия}/MSBuild
    /// (или artifacts/native-engine/{rid}/{версия}/MSBuild при кросс-сборке).
    /// </summary>
    private static string NativeEngine(Sdk sdk, string rid)
    {
        var isHere = rid == Precompile.Here && !NeedsCrossTargets(rid);
        var suffix = isHere ? sdk.Version : $"{rid}-{sdk.Version}";
        var target = isHere ? Host.At($"artifacts/native-engine/{sdk.Version}") : Host.At($"artifacts/native-engine/{rid}/{sdk.Version}");
        var worker = WorkerDirectory(sdk);
        var (crossArgs, crossState) = CrossPublish(rid);
        var state = $"{Host.Hash(worker, Host.Files(worker))} {Host.Hash(Host.Root, [.. Host.Sources(Host.At("engine/native")), .. Host.Sources(Host.At("engine/weave"))])} {Packages.State} {crossState} {Rules}";
        var exe = ExeFor(rid);
        Once($"движок в машинном коде для SDK {sdk.Version} ({rid})", $"native-engine-{suffix}", state, target, () =>
        {
            var targetSdk = rid == Precompile.Here ? SdkDirectory(sdk) : Packages.TargetSdk(sdk.Version, rid);
            var woven = Host.At($"artifacts/obj/woven-{suffix}");
            var output = Host.At($"artifacts/obj/native-engine-{suffix}-out");
            Host.Delete(output);
            Tool("engine/weave");
            Host.Run("dotnet", ["build", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At("engine/native/hooks/Sfah.Native.csproj"), "-o", Host.At("artifacts/hooks")]);
            Host.Run("dotnet", [Host.At("artifacts/weave/weave.dll"), targetSdk, worker, Host.At("artifacts/hooks/Sfah.Native.dll"), woven]);
            Host.Run("dotnet",
            [
                "publish", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At("engine/native/Sfah.Engine.Native.csproj"), "-r", rid,
                $"-p:WorkerFramework={sdk.Framework}", $"-p:WovenDir={Host.Slashes(woven)}", $"-p:BaseIntermediateOutputPath={Host.At($"artifacts/obj/native-engine-{suffix}")}/", .. crossArgs, "-o", output,
            ]);
            Directory.CreateDirectory(target);
            File.Move(Path.Combine(output, "MSBuild.Native" + exe), Path.Combine(target, "MSBuild" + exe));
        });
        return target;
    }

    /// <summary>Версии SDK и коммиты github.com/dotnet/dotnet, из которых собран их Roslyn.</summary>
    public static List<(string Version, string Commit)> Versions() =>
        [.. File.ReadLines(Host.At("roslyn/versions.txt")).Where(line => line.Trim() is not "" and not ['#', ..])
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Select(parts => (parts[0], parts[1]))];

    public static string[] Patches(string sdk) =>
        [.. Directory.GetFiles(Host.At($"roslyn/patches/{sdk}"), "*.patch").Order(StringComparer.Ordinal)];

    private static List<Sdk> Sdks() => [.. Versions().Select(v => new Sdk(v.Version, v.Commit))];

    private static string WorkerDirectory(Sdk sdk) => Host.At($"artifacts/workers/roslyn-{sdk.Version}");

    private static string FetchState(Sdk sdk) => $"{sdk.Commit} {string.Join(',', Sparse)} {Host.Hash(Host.Root, Patches(sdk.Version))}";

    private static string RoslynState(Sdk sdk) => $"{FetchState(sdk)} {Host.Hash(Host.Root, Host.Sources(Host.At("roslyn/build")))} {Rules}";

    private static string WorkerState(Sdk sdk, bool release) => $"{RoslynState(sdk)} {Host.Hash(Host.Root, [.. Host.Sources(Host.At("worker")), .. Host.Sources(Host.At("engine/host"))])} {(release ? "release" : "dev")}";

    /// <summary>Исходники тех коммитов, из которых собран SDK, с нашими патчами: .roslyn/{версия}.</summary>
    private static void Fetch(Sdk sdk)
    {
        var directory = Host.At($".roslyn/{sdk.Version}");
        var stamp = Path.Combine(directory, ".fetched");
        var state = FetchState(sdk);
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state)
        {
            Console.WriteLine($"исходники Roslyn для SDK {sdk.Version}: уже есть");
            return;
        }
        Host.Delete(directory);
        Host.Run("git", ["init", "-q", directory]);
        void Git(params string[] arguments) => Host.Run("git", ["-C", directory, .. arguments]);
        // Патчи написаны для LF, а git на Windows поставил бы CRLF. Пути в Roslyn бывают длиннее 260 знаков.
        Git("config", "core.autocrlf", "false");
        Git("config", "core.eol", "lf");
        Git("config", "core.longpaths", "true");
        Git("remote", "add", "origin", "https://github.com/dotnet/dotnet");
        Git(["sparse-checkout", "set", "--cone", .. Sparse]);
        Git("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", sdk.Commit);
        Git("checkout", "-q", "FETCH_HEAD");
        Git(["apply", "--whitespace=nowarn", .. Patches(sdk.Version)]);
        File.WriteAllText(stamp, state);
        Console.WriteLine($"исходники Roslyn для SDK {sdk.Version}: {sdk.Commit}");
    }

    /// <summary>Roslyn с патчами: artifacts/roslyn/{версия}.</summary>
    private static void Roslyn(Sdk sdk)
    {
        Fetch(sdk);
        var target = Host.At($"artifacts/roslyn/{sdk.Version}");
        Once($"Roslyn с патчами для SDK {sdk.Version}", $"roslyn-{sdk.Version}", RoslynState(sdk), target, () =>
        {
            var stock = Path.Combine(SdkDirectory(sdk), "Roslyn", "bincore");
            var source = Host.At($".roslyn/{sdk.Version}/src/roslyn/src/Compilers");
            var prepared = Host.At($"artifacts/obj/roslyn-{sdk.Version}");
            Host.Delete(prepared);
            Tool("roslyn/build/prepare");
            Prepare("Microsoft.CodeAnalysis", "Core/Portable/CodeAnalysisResources.resx");
            Prepare("Microsoft.CodeAnalysis.CSharp", "CSharp/Portable/CSharpResources.resx");
            Host.Run("dotnet",
            [
                "build", .. Host.Frugal, "-noAutoResponse", "-v", "q", "-c", "Release",
                Path.Combine(source, "CSharp", "Portable", "Microsoft.CodeAnalysis.CSharp.csproj"),
                $"-p:DirectoryBuildPropsPath={Host.Slashes(Host.At("roslyn/build/Compiler.props"))}",
                $"-p:DirectoryBuildTargetsPath={Host.Slashes(Host.At("roslyn/build/Compiler.targets"))}",
                "-p:ImportDirectoryPackagesProps=false",
                "-p:TargetFrameworks=net10.0", "-p:DotNetBuildSourceOnly=true",
                PathMap,
                $"-p:PreparedDir={Host.Slashes(prepared)}", $"-p:CompilerObj={Host.Slashes(prepared)}",
                "-o", target,
            ]);

            void Prepare(string assembly, string resources) =>
                Host.Run("dotnet", [Host.At("artifacts/prepare/prepare.dll"), Path.Combine(stock, assembly + ".dll"), Path.Combine(source, resources), assembly, prepared]);
        });
    }

    /// <summary>Воркер под SDK: artifacts/workers/roslyn-{версия}. Рядом с ним лежат сборки Roslyn с патчами.</summary>
    private static void Worker(Sdk sdk, bool release)
    {
        Roslyn(sdk);
        var target = WorkerDirectory(sdk);
        Once($"воркер для SDK {sdk.Version}", $"worker-{sdk.Version}", WorkerState(sdk, release), target, () =>
        {
            string[] patched = [.. new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" }.Select(name => Host.At($"artifacts/roslyn/{sdk.Version}/{name}"))];
            var opened = Host.At($"artifacts/publicized/{sdk.Version}");
            var objects = Host.At($"artifacts/obj/{sdk.Version}");
            Host.Delete(objects);
            Host.Delete(objects + "-engine");
            Tool("worker/publicize");
            Host.Run("dotnet", [Host.At("artifacts/publicize/publicize.dll"), opened, .. patched]);
            string[] clean = release ? ["-p:DebugType=none", "-p:DebugSymbols=false", PathMap] : [];
            Host.Run("dotnet",
            [
                "build", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At("worker/Sfah.Worker.Roslyn.csproj"),
                $"-p:WorkerFramework={sdk.Framework}", $"-p:PublicizedDir={Host.Slashes(opened)}",
                $"-p:BaseIntermediateOutputPath={Host.Slashes(objects)}/", .. clean,
                "-o", target,
            ]);
            foreach (var file in patched)
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            // Процесс, который выполняет цели, компилируется против MSBuild этого же SDK: он пользуется его внутренними членами.
            var msbuild = Host.At($"artifacts/opened/{sdk.Version}");
            var stock = SdkDirectory(sdk);
            Host.Run("dotnet", [Host.At("artifacts/publicize/publicize.dll"), msbuild, Path.Combine(stock, "Microsoft.Build.dll"), Path.Combine(stock, "Microsoft.Build.Framework.dll")]);
            Host.Run("dotnet",
            [
                "build", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At("engine/host/Sfah.Engine.Host.csproj"),
                $"-p:WorkerFramework={sdk.Framework}", $"-p:OpenedDir={Host.Slashes(msbuild)}",
                $"-p:BaseIntermediateOutputPath={Host.Slashes(objects)}-engine/", .. clean,
                "-o", target,
            ]);
        });
    }

    private static string KotlinDirectory => Host.At("artifacts/workers/kotlin");

    /// <summary>Воркер Kotlin: artifacts/workers/kotlin. Один и тот же для всех платформ.</summary>
    private static void Kotlin() =>
        Once("воркер Kotlin", "worker-kotlin", $"{KotlinWorker.State} {Rules}", KotlinDirectory, () => KotlinWorker.Assemble(KotlinDirectory, Host.At("artifacts/obj/kotlin-jars")));

    /// <summary>Библиотека слежки этой системы. В архивы для других платформ её собирает packaging/release.cs.</summary>
    public static readonly string TracerName = OperatingSystem.IsMacOS() ? "libsfah_trace.dylib" : "libsfah_trace.so";

    /// <summary>Слежка за файлами, которые трогают задачи сборки. На Windows её нет, и там собирает MSBuild.</summary>
    /// <returns>Файл библиотеки, null: на этой системе её нет.</returns>
    public static string? Tracer()
    {
        var manifest = Host.At("engine/trace/Cargo.toml");
        if (OperatingSystem.IsMacOS())
        {
            // Библиотеку без нужной архитектуры загрузчик не пропускает, а завершает программу. У protoc из Grpc.Tools на Mac только x64.
            string[] targets = ["aarch64-apple-darwin", "x86_64-apple-darwin"];
            Host.Run("rustup", ["target", "add", .. targets]);
            foreach (var target in targets)
                Host.Run("cargo", ["build", "--release", "--locked", "--manifest-path", manifest, "--target", target, "--target-dir", Host.At("target/trace")],
                    [("CARGO_ENCODED_RUSTFLAGS", $"--remap-path-prefix={Host.Root}=/sfah")]);
            var both = Host.At($"target/trace/{TracerName}");
            Host.Run("lipo", ["-create", "-output", both, .. targets.Select(target => Host.At($"target/trace/{target}/release/{TracerName}"))]);
            return both;
        }
        if (OperatingSystem.IsLinux())
            Host.Run("cargo", ["build", "--release", "--manifest-path", manifest, "--target-dir", Host.At("target/trace")]);
        return OperatingSystem.IsLinux() ? Host.At($"target/trace/release/{TracerName}") : null;
    }

    private static string MavenDirectory => Host.At("artifacts/workers/maven");

    /// <summary>Подмена загрузчика Gradle: artifacts/workers/maven. Одна и та же для всех платформ.</summary>
    private static void Maven() =>
        Once("загрузчик Gradle", "worker-maven", $"{MavenHook.State} {Rules}", MavenDirectory, () => MavenHook.Assemble(MavenDirectory));

    /// <summary>
    /// Свои файлы движка Gradle для каждой поддержанной версии: artifacts/gradle/{версия}. Каждая версия собирается против своего стокового архива,
    /// он скачивается один раз. В выпуск идут все, в сборку для себя — только основная: на версию уходит несколько минут.
    /// SFAH_GRADLE_VERSIONS называет версии через запятую или all.
    /// </summary>
    private static List<string> GradleOverlays(bool release)
    {
        if (OperatingSystem.IsWindows())
            return [];
        var engine = Host.At("gradle/engine");
        var state = Host.Hash(engine, [Path.Combine(engine, "build.cs"), Path.Combine(engine, "pins.json"), Path.Combine(engine, "lib", "Work.cs"),
            .. new[] { "java", "plugins", "workers", "compat", "init", "patches" }.Select(f => Path.Combine(engine, f)).Where(Directory.Exists).SelectMany(Host.Files)]);
        var all = JsonNode.Parse(File.ReadAllText(Path.Combine(engine, "patches/gradle/versions.json")))!.AsObject().Select(v => v.Key);
        string[] chosen = Environment.GetEnvironmentVariable("SFAH_GRADLE_VERSIONS") switch
        {
            "all" => [.. all],
            { Length: > 0 } some => some.Split(','),
            _ => release ? [.. all] : [(string)JsonNode.Parse(File.ReadAllText(Path.Combine(engine, "pins.json")))!["gradle"]!["version"]!],
        };
        var folders = new List<string>();
        foreach (var version in chosen)
        {
            var target = Host.At($"artifacts/gradle/{version}");
            Once($"движок Gradle {version}", $"gradle-{version}", state, target, () => Host.Run("dotnet", ["run", "--file", Path.Combine(engine, "build.cs"), "--", "overlay", version, target]));
            folders.Add(target);
        }
        return folders;
    }

    /// <summary>
    /// Программы, которые сверяют воркер с доказанной моделью, берут его исходники. Запускает их <c>mise run verified</c>, а собираются они здесь:
    /// новый файл воркера, без которого они не собираются, виден сразу.
    /// </summary>
    private static void Compared()
    {
        var state = $"{Host.Hash(Host.Root, [.. Host.Sources(Host.At("worker/src")), .. Host.Sources(Host.At("engine/host")), .. Host.Sources(Host.At("verified/reuse"))])} {Rules}";
        foreach (var name in new[] { "against", "against-answers" })
        {
            var target = Host.At($"artifacts/compared/{name}");
            Once($"сверка с моделью, {name}", $"compared-{name}", state, target,
                () => Host.Run("dotnet", ["build", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At($"verified/reuse/{name}/{name}.csproj"), "-o", target]));
        }
    }

    /// <summary>Собирает вспомогательную программу в artifacts/{имя её папки}.</summary>
    private static void Tool(string directory)
    {
        var name = Path.GetFileName(directory);
        Host.Run("dotnet", ["build", .. Host.Frugal, "-v", "q", "-c", "Release", Host.At($"{directory}/{name}.csproj"), "-o", Host.At($"artifacts/{name}")]);
    }

    /// <summary>
    /// Собирает папку, если изменились исходники или то, что в ней лежит. Отметка пишется последней и отдельно от результата,
    /// поэтому прерванная сборка и испорченный файл собираются заново, с пустой папки.
    /// </summary>
    private static void Once(string what, string name, string state, string target, Action build)
    {
        var stamp = Host.At($"artifacts/stamps/{name}");
        string Done() => $"{state} {Host.Hash(target, Host.Files(target))}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == Done())
        {
            Console.WriteLine($"{what}: уже собран");
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.Delete(stamp);
        Host.Delete(target);
        build();
        File.WriteAllText(stamp, Done());
        Console.WriteLine($"{what}: {target}");
    }

    /// <summary>Папка .NET, из SDK которой взяты сборки.</summary>
    public static string DotnetDirectory => Path.GetFullPath(Path.Combine(SdkDirectory(Sdks()[^1]), "..", ".."));

    private static string SdkDirectory(Sdk sdk)
    {
        // Строка вида: 10.0.404 [/usr/share/dotnet/sdk]
        var line = Host.Output("dotnet", "--list-sdks").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(sdk.Version + " [", StringComparison.Ordinal))
            ?? throw new Refusal($"не установлен .NET SDK {sdk.Version}, его ставит scripts/mise install");
        return Path.Combine(line[(sdk.Version.Length + 2)..^1], sdk.Version);
    }
}
