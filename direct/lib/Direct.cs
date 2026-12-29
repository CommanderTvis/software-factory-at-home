// Прямой компилятор: исходники закреплённого коммита .NET, наши патчи и код из direct/compiler. Подключается через #:include.
// JIT и библиотеки среды не собираются, их даёт опубликованный пакет ILCompiler той же версии.
#:include ../../scripts/lib/Probe.cs
#:include Proof.cs

using System.Globalization;

internal static class Direct
{
    public const string Sdk = "11.0.100";
    public const string Version = "11.0.0";

    /// <summary>То, от чего зависит любой замер: по хешам этих папок паспорт узнаёт код.</summary>
    public static readonly string[] Code = ["direct/build", "direct/lib", "direct/patches", "direct/compiler"];

    /// <summary>Первые три папки нужны сборке. Остальные только читаются: контракты среды и поведение, которое надо повторить.</summary>
    private static readonly string[] Sparse =
    [
        "src/runtime/src/coreclr/tools", "src/runtime/src/libraries/Common", "src/runtime/src/tools/illink/src/ILLink.Shared",
        "src/runtime/src/coreclr/jit", "src/runtime/src/coreclr/gcinfo", "src/runtime/src/coreclr/inc", "src/runtime/src/coreclr/nativeaot",
    ];

    public static string Source => Host.At("artifacts/direct/src");
    /// <summary>Быстрая сборка для разработки: сам компилятор работает под JIT.</summary>
    public static string Dev => Host.At("artifacts/direct/dev");
    /// <summary>Сборка для замеров: сам компилятор собран NativeAOT, как опубликованный.</summary>
    public static string Tools => Host.At("artifacts/direct/bin");

    public static string Packages => Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } path ? path
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");

    /// <summary>Опубликованный компилятор: эталон, с которым сверяется поведение.</summary>
    public static string Stock => Path.Combine(Packages, $"runtime.linux-x64.microsoft.dotnet.ilcompiler/{Version}/tools");

    private static string Commit => File.ReadLines(Host.At("roslyn/versions.txt")).First(line => line.StartsWith(Sdk + " ", StringComparison.Ordinal)).Split(' ')[1];

    private static string[] Patches => [.. Directory.GetFiles(Host.At("direct/patches"), "*.patch").Order(StringComparer.Ordinal)];

    /// <summary>Исходники с патчами. Правки в них не теряются: пока есть незаписанные в патчи изменения, папка не трогается.</summary>
    public static void Fetch()
    {
        var stamp = Path.Combine(Source, ".git/sfah-fetched");
        if (File.Exists(stamp) && File.ReadAllText(stamp) == State())
            return;
        if (Directory.Exists(Source) && Host.Output("git", "-C", Source, "status", "--porcelain").Length > 0)
            throw new Refusal($"в {Source} есть правки: запишите их командой patch или удалите папку");
        Host.Delete(Source);
        Host.Run("git", ["init", "-q", Source]);
        void Git(params string[] arguments) => Host.Run("git", ["-C", Source, .. arguments]);
        Git("config", "core.autocrlf", "false");
        Git("config", "user.name", "direct");
        Git("config", "user.email", "direct@localhost");
        Git("remote", "add", "origin", "https://github.com/dotnet/dotnet");
        Git(["sparse-checkout", "set", "--cone", .. Sparse]);
        Git("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", Commit);
        Git("checkout", "-q", "FETCH_HEAD");
        Git("tag", "stock");
        foreach (var patch in Patches)
        {
            Git("apply", "--index", "--whitespace=nowarn", patch);
            Git("commit", "-q", "-m", Path.GetFileNameWithoutExtension(patch));
        }
        File.WriteAllText(stamp, State());
    }

    private static string State() => $"{Commit} {string.Join(',', Sparse)} {Host.Hash(Host.Root, Patches)}";

    /// <summary>Записывает правки в исходниках в direct/patches: коммиты поверх stock, по патчу на коммит.</summary>
    public static void WritePatches()
    {
        if (Host.Output("git", "-C", Source, "status", "--porcelain").Length > 0)
            throw new Refusal($"сначала закоммитьте правки в {Source}");
        foreach (var old in Patches)
            File.Delete(old);
        foreach (var commit in Host.Output("git", "-C", Source, "rev-list", "--reverse", "stock..HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Host.Output("git", "-C", Source, "log", "-1", "--format=%s", commit).Trim();
            File.WriteAllText(Host.At($"direct/patches/{name}.patch"), Host.Output("git", "-C", Source, "diff", "--no-color", "--full-index", $"{commit}~", commit));
        }
        File.WriteAllText(Path.Combine(Source, ".git/sfah-fetched"), State());
    }

    /// <summary>Собирает компилятор: под JIT для разработки или NativeAOT для замеров.</summary>
    public static void Build(bool dev)
    {
        Proof.Place(dev ? Dev : Tools);
        Fetch();
        var stamp = Host.At($"artifacts/stamps/direct-{(dev ? "dev" : "bin")}");
        var state = $"{Host.Hash(Source, Sources())} {Host.Hash(Host.Root, [.. Host.Files(Host.At("direct/build")), .. Host.Files(Host.At("direct/compiler"))])}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state)
            return;
        if (!Directory.Exists(Stock))
            throw new Refusal($"нет опубликованного компилятора {Stock}: опубликуйте любую программу с PublishAot под linux-x64");
        Compile(dev, dev ? "direct-dev" : "direct", dev ? Dev : Host.At("artifacts/obj/direct/bin"), Host.At("direct/compiler"));
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.WriteAllText(stamp, state);
    }

    /// <summary>Собирает под JIT компилятор с нашим кодом из другой папки: так в него вносят намеренные ошибки.</summary>
    public static string BuildVariant(string code, string name)
    {
        Fetch();
        var output = Host.At($"artifacts/direct/{name}/bin");
        Compile(dev: true, $"direct-{name}", output, code);
        return output;
    }

    private static void Compile(bool dev, string name, string output, string code) => Host.Run("dotnet",
    [
        dev ? "build" : "publish", "-m:3", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true", "-noAutoResponse", "-v", "q", "-clp:ErrorsOnly", "-c", "Release",
        "-r", "linux-x64", Path.Combine(Source, "src/runtime/src/coreclr/tools/aot/ILCompiler/ILCompiler.csproj"),
        $"-p:DirectoryBuildPropsPath={Host.At("direct/build/Direct.props")}", $"-p:DirectoryBuildTargetsPath={Host.At("direct/build/Direct.targets")}",
        "-p:ImportDirectoryPackagesProps=false", "-p:DotNetBuildSourceOnly=true", $"-p:PublishAot={(dev ? "false" : "true")}", $"-p:DirectCode={code}/",
        $"-p:IlcObj={Host.At($"artifacts/obj/{name}/")}", $"-p:OutputPath={output}/", $"-p:PublishDir={Tools}/",
    ]);

    /// <summary>
    /// Где компилятор проводит время, для сборки его самого: какие ветви горячие и что звать напрямую. Программу компилирует сборка под JIT со счётчиками,
    /// dotnet-pgo из тех же исходников переводит запись в direct/build/profile/ilc.mibc. Поведение программы от профиля не зависит, только скорость компилятора.
    /// </summary>
    public static void Profile(string response, string libraries)
    {
        Build(dev: true);
        string root = Host.At("artifacts/direct/profile"), trace = Path.Combine(root, "ilc.nettrace"), tool = Path.Combine(root, "tool");
        Host.Delete(root);
        Directory.CreateDirectory(root);
        Host.Run("dotnet",
        [
            "build", "-m:3", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true", "-noAutoResponse", "-v", "q", "-clp:ErrorsOnly", "-c", "Release",
            Path.Combine(Source, "src/runtime/src/coreclr/tools/dotnet-pgo/dotnet-pgo.csproj"),
            $"-p:DirectoryBuildPropsPath={Host.At("direct/build/Direct.props")}", $"-p:DirectoryBuildTargetsPath={Host.At("direct/build/Direct.targets")}",
            "-p:ImportDirectoryPackagesProps=false", "-p:DotNetBuildSourceOnly=true", "-p:TraceEventVersion=3.1.28", "-p:NetCoreAppMinimum=net11.0", "-p:NetCoreAppCurrent=net11.0", $"-p:RuntimeBinDir={root}/", $"-p:IlcObj={Host.At("artifacts/obj/direct-profile/")}", $"-p:OutDir={tool}/",
        ]);
        var mine = Path.Combine(root, "ilc.rsp");
        File.WriteAllLines(mine, File.ReadLines(response).Select(line => line.StartsWith("-o:", StringComparison.Ordinal) ? "-o:" + Path.Combine(root, "program") : line));
        // Пути в файле ответов считаются от папки проекта: он лежит в obj/Release/net11.0/linux-x64/native.
        var project = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(response)!, "../../../../.."));
        Host.Run("dotnet", [Path.Combine(Dev, "ilc.dll"), "@" + mine],
        [
            ("SFAH_DIRECT_JIT", "1"), ("SFAH_DIRECT_LINK", libraries), ("SFAH_DIRECT_LINK_CACHE", "off"), ("ILC_DIRECT_GRAPH", "1"), ("ILC_DIRECT_GC", "1"),
            ("DOTNET_ReadyToRun", "0"), ("DOTNET_TieredCompilation", "1"), ("DOTNET_TC_QuickJitForLoops", "1"), ("DOTNET_TieredPGO", "1"), ("DOTNET_TC_CallCounting", "0"), ("DOTNET_TieredPGO_InstrumentOnlyHotCode", "0"),
            ("DOTNET_EnableEventPipe", "1"), ("DOTNET_EventPipeOutputPath", trace), ("DOTNET_EventPipeCircularMB", "2048"), ("DOTNET_EventPipeConfig", "Microsoft-Windows-DotNETRuntime:0x1F000080018:5"),
        ], project);
        var made = Path.Combine(root, "ilc.mibc");
        Host.Run("dotnet", [Path.Combine(tool, "dotnet-pgo.dll"), "create-mibc", "-t", trace, "-o", made]);
        if (new FileInfo(made).Length < 100_000)
            throw new Refusal($"{made} почти пуст: счётчики не записались");
        File.Copy(made, Host.At("direct/build/profile/ilc.mibc"), overwrite: true);
        Console.WriteLine($"готово: direct/build/profile/ilc.mibc, {new FileInfo(made).Length} байт");
    }

    private static IEnumerable<string> Sources() =>
        Sparse.Take(3).SelectMany(directory => Host.Files(Path.Combine(Source, directory))).Where(file => Path.GetExtension(file) is ".cs" or ".csproj" or ".props" or ".targets" or ".resx" or ".projitems");

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
