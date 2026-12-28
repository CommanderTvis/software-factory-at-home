// Прямой компилятор: исходники закреплённого коммита .NET, наши патчи и код из direct/compiler. Подключается через #:include.
// JIT и библиотеки среды не собираются, их даёт опубликованный пакет ILCompiler той же версии.
#:include ../../scripts/lib/Probe.cs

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
        Fetch();
        var stamp = Host.At($"artifacts/stamps/direct-{(dev ? "dev" : "bin")}");
        var state = $"{Host.Hash(Source, Sources())} {Host.Hash(Host.Root, [.. Host.Files(Host.At("direct/build")), .. Host.Files(Host.At("direct/compiler"))])}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state)
            return;
        if (!Directory.Exists(Stock))
            throw new Refusal($"нет опубликованного компилятора {Stock}: опубликуйте любую программу с PublishAot под linux-x64");
        var name = dev ? "direct-dev" : "direct";
        Host.Run("dotnet",
        [
            dev ? "build" : "publish", "-m:3", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true", "-noAutoResponse", "-v", "q", "-clp:ErrorsOnly", "-c", "Release",
            "-r", "linux-x64", Path.Combine(Source, "src/runtime/src/coreclr/tools/aot/ILCompiler/ILCompiler.csproj"),
            $"-p:DirectoryBuildPropsPath={Host.At("direct/build/Direct.props")}", $"-p:DirectoryBuildTargetsPath={Host.At("direct/build/Direct.targets")}",
            "-p:ImportDirectoryPackagesProps=false", "-p:DotNetBuildSourceOnly=true", $"-p:PublishAot={(dev ? "false" : "true")}",
            $"-p:IlcObj={Host.At($"artifacts/obj/{name}/")}", $"-p:OutputPath={(dev ? Dev : Host.At($"artifacts/obj/{name}/bin"))}/", $"-p:PublishDir={Tools}/",
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.WriteAllText(stamp, state);
    }

    private static IEnumerable<string> Sources() =>
        Sparse.Take(3).SelectMany(directory => Host.Files(Path.Combine(Source, directory))).Where(file => Path.GetExtension(file) is ".cs" or ".csproj" or ".props" or ".targets" or ".resx" or ".projitems");

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
