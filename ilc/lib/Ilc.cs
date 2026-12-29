// ILC для опытов: исходники закреплённого коммита, патчи и сборка только управляемой части. Подключается через #:include.
// JIT, jitinterface и библиотеки среды не собираются, их даёт опубликованный пакет ILCompiler той же версии.
#:include ../../scripts/lib/Probe.cs

using System.Globalization;

internal static class Ilc
{
    public const string Sdk = "11.0.100";
    public const string Version = "11.0.0";

    /// <summary>Система, на которой идёт сборка: компилятор собирается для неё, и программы по умолчанию тоже.</summary>
    public static readonly string Rid = OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-x64";

    /// <summary>Система, для которой собираются программы. Другую, чем <see cref="Rid"/>, назначает только проверка ilc/mac-cross.cs.</summary>
    public static string Target { get; set; } = Rid;

    /// <summary>То, от чего зависит любой замер ILC: по хешам этих папок паспорт узнаёт код.</summary>
    public static readonly string[] Code = ["ilc/build", "ilc/lib", "ilc/patches", "ilc/subjects"];

    /// <summary>Хватает для сборки компилятора и библиотеки TypeLoader. Остальное в runtime им не нужно.</summary>
    private static readonly string[] Sparse =
    [
        "src/runtime/src/coreclr/tools", "src/runtime/src/libraries/Common", "src/runtime/src/tools/illink/src/ILLink.Shared",
        "src/runtime/src/coreclr/nativeaot/System.Private.TypeLoader", "src/runtime/src/coreclr/nativeaot/Common",
        "src/runtime/src/coreclr/nativeaot/System.Private.CoreLib/src/System/Runtime/CompilerServices", "src/runtime/src/libraries/System.Private.CoreLib/src/System",
    ];

    public static string Source => Host.At("artifacts/ilc/src");
    public static string Tools => Host.At("artifacts/ilc/bin");

    public static string Packages => Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } path ? path
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");

    /// <summary>Библиотека среды с правками для раздельной сборки. В обычной сборке остаётся опубликованная.</summary>
    public static string TypeLoader => TypeLoaderFor(Rid);

    /// <summary>В ней есть код, который знает раскладку параметров процессора, поэтому у каждой системы она своя.</summary>
    private static string TypeLoaderFor(string rid) => Host.At($"artifacts/ilc/bin/separate/{(rid == "linux-x64" ? "" : rid + "/")}System.Private.TypeLoader.dll");

    /// <summary>Опубликованный компилятор: эталон, с которым сверяется любой вывод.</summary>
    public static string Stock => Path.Combine(Packages, $"runtime.{Rid}.microsoft.dotnet.ilcompiler/{Version}/tools");

    public static string Commit => File.ReadLines(Host.At("roslyn/versions.txt")).First(line => line.StartsWith(Sdk + " ", StringComparison.Ordinal)).Split(' ')[1];

    private static string[] Patches => [.. Directory.GetFiles(Host.At("ilc/patches"), "*.patch").Order(StringComparer.Ordinal)];

    /// <summary>Исходники с патчами. Правки в них не теряются: пока есть незаписанные в патчи изменения, папка не трогается.</summary>
    public static void Fetch()
    {
        var stamp = Path.Combine(Source, ".git/sfah-fetched");
        var state = $"{Commit} {string.Join(',', Sparse)} {Host.Hash(Host.Root, Patches)}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state)
            return;
        if (Directory.Exists(Source) && Host.Output("git", "-C", Source, "status", "--porcelain").Length > 0)
            throw new Refusal($"в {Source} есть правки: запишите их командой patch или удалите папку");
        Host.Delete(Source);
        Host.Run("git", ["init", "-q", Source]);
        void Git(params string[] arguments) => Host.Run("git", ["-C", Source, .. arguments]);
        Git("config", "core.autocrlf", "false");
        Git("config", "user.name", "ilc");
        Git("config", "user.email", "ilc@localhost");
        Git("remote", "add", "origin", "https://github.com/dotnet/dotnet");
        Git(["sparse-checkout", "set", "--cone", .. Sparse]);
        Git("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", Commit);
        Git("checkout", "-q", "FETCH_HEAD");
        Git("tag", "stock");
        // Каждый патч — свой коммит: команда patch пишет их обратно по одному.
        foreach (var patch in Patches)
        {
            Git("apply", "--index", "--whitespace=nowarn", patch);
            Git("commit", "-q", "-m", Path.GetFileNameWithoutExtension(patch));
        }
        File.WriteAllText(stamp, state);
    }

    /// <summary>Записывает коммиты поверх stock обратно в ilc/patches, по патчу на коммит.</summary>
    public static void WritePatches()
    {
        if (Host.Output("git", "-C", Source, "status", "--porcelain").Length > 0)
            throw new Refusal($"сначала закоммитьте правки в {Source}");
        foreach (var old in Patches)
            File.Delete(old);
        foreach (var commit in Host.Output("git", "-C", Source, "rev-list", "--reverse", "stock..HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Host.Output("git", "-C", Source, "log", "-1", "--format=%s", commit).Trim();
            File.WriteAllText(Host.At($"ilc/patches/{name}.patch"), Host.Output("git", "-C", Source, "diff", "--no-color", "--full-index", $"{commit}~", commit));
        }
        File.WriteAllText(Path.Combine(Source, ".git/sfah-fetched"), $"{Commit} {string.Join(',', Sparse)} {Host.Hash(Host.Root, Patches)}");
    }

    /// <summary>Собирает ILC с патчами, сам он тоже NativeAOT, как опубликованный.</summary>
    public static void Build()
    {
        Fetch();
        var stamp = Host.At("artifacts/stamps/ilc");
        var state = $"{Host.Hash(Source, Sources())} {Host.Hash(Host.Root, Host.Files(Host.At("ilc/build")))}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state && File.Exists(Path.Combine(Tools, "ilc")) && File.Exists(TypeLoader) && File.Exists(Path.Combine(Tools, "clang-objects")))
            return;
        if (!Directory.Exists(Stock))
            Restore(Prepare(Subject.Find("hello")), Subject.Find("hello"));
        Compile("artifacts/ilc/bin", "ilc");
        // Библиотеки для других систем устарели вместе с компилятором.
        Host.Delete(Host.At("artifacts/ilc/bin/separate"));
        CompileTypeLoader(Rid);
        // Под именем с clang тот же файл работает компоновщиком раздельной сборки.
        File.Delete(Path.Combine(Tools, "clang-objects"));
        File.CreateSymbolicLink(Path.Combine(Tools, "clang-objects"), "ilc");
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.WriteAllText(stamp, state);
    }

    /// <summary>Собирает исходники как есть в папку <paramref name="output"/>, промежуточные файлы в artifacts/obj/<paramref name="name"/>.</summary>
    public static string Compile(string output, string name)
    {
        Host.Run("dotnet",
        [
            "publish", "-m:3", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true", "-noAutoResponse", "-v", "q", "-clp:ErrorsOnly", "-c", "Release",
            "-r", Rid, Path.Combine(Source, "src/runtime/src/coreclr/tools/aot/ILCompiler/ILCompiler.csproj"),
            $"-p:DirectoryBuildPropsPath={Host.At("ilc/build/Ilc.props")}", $"-p:DirectoryBuildTargetsPath={Host.At("ilc/build/Ilc.targets")}",
            "-p:ImportDirectoryPackagesProps=false", "-p:DotNetBuildSourceOnly=true", "-p:PublishAot=true",
            $"-p:IlcObj={Host.At($"artifacts/obj/{name}/")}", $"-p:OutputPath={Host.At($"artifacts/obj/{name}/bin/")}", $"-p:PublishDir={Host.At(output)}/",
        ]);
        return Host.At(output);
    }

    /// <summary>Нужен уже восстановленный пакет среды для <paramref name="rid"/>.</summary>
    public static void CompileTypeLoader(string rid)
    {
        Host.Run("dotnet",
        [
            "build", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true", "-noAutoResponse", "-v", "q", "-clp:ErrorsOnly", "-c", "Release",
            Path.Combine(Source, "src/runtime/src/coreclr/nativeaot/System.Private.TypeLoader/src/System.Private.TypeLoader.csproj"),
            $"-p:DirectoryBuildPropsPath={Host.At("ilc/build/TypeLoader.props")}", $"-p:DirectoryBuildTargetsPath={Host.At("ilc/build/TypeLoader.targets")}",
            "-p:ImportDirectoryPackagesProps=false", $"-p:IlcTarget={rid}",
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(TypeLoaderFor(rid))!);
        File.Copy(Host.At($"artifacts/obj/ilc-typeloader-{rid}/out/System.Private.TypeLoader.dll"), TypeLoaderFor(rid), overwrite: true);
    }

    private static IEnumerable<string> Sources() =>
        Sparse.SelectMany(directory => Host.Files(Path.Combine(Source, directory))).Where(file => Path.GetExtension(file) is ".cs" or ".csproj" or ".props" or ".targets" or ".resx" or ".projitems");

    /// <summary>Рабочая копия программы: artifacts/ilc/work/имя. Возвращает папку проекта.</summary>
    public static string Prepare(Subject subject)
    {
        var directory = Host.At($"artifacts/ilc/work/{subject.Name}");
        var stamp = directory + ".ready";
        var state = subject.Url is null ? Host.Hash(Host.Root, Host.Files(Host.At($"ilc/subjects/{subject.Name}")))
            : $"{subject.Commit} {Host.Hash(Host.Root, [Host.At($"ilc/subjects/{subject.Name}.patch")])}";
        if (!File.Exists(stamp) || File.ReadAllText(stamp) != state)
        {
            Host.Delete(directory);
            if (subject.Url is null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
                Host.Copy(Host.At($"ilc/subjects/{subject.Name}"), directory);
            }
            else
            {
                Host.Run("git", ["init", "-q", directory]);
                Host.Run("git", ["-C", directory, "fetch", "-q", "--depth", "1", subject.Url, subject.Commit!]);
                Host.Run("git", ["-C", directory, "checkout", "-q", "FETCH_HEAD"]);
                Host.Run("git", ["-C", directory, "submodule", "-q", "update", "--init", "--depth", "1"]);
                Host.Run("git", ["apply", "--whitespace=nowarn", $"--directory=artifacts/ilc/work/{subject.Name}", "--unsafe-paths", Host.At($"ilc/subjects/{subject.Name}.patch")]);
            }
            File.WriteAllText(stamp, state);
        }
        return Path.Combine(directory, subject.Project);
    }

    public static void Restore(string project, Subject subject) =>
        Probe.Run("dotnet", ["restore", "-r", Target, "-p:Configuration=Release", Path.Combine(project, subject.Assembly + ".csproj")], project, Quiet).Require();

    public static readonly (string, string?)[] Quiet = [("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("MSBUILDDISABLENODEREUSE", "1"), ("SfahDisabled", "true")];

    /// <summary>Аргументы publish одни и те же во всех замерах.</summary>
    public static string[] Publish(string project, Subject subject, params string[] more) =>
        ["publish", Path.Combine(project, subject.Assembly + ".csproj"), "-c", "Release", "-r", Target, "--no-restore", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-v", "m", .. more];

    public static string Native(string project) => Path.Combine(project, $"obj/Release/net11.0/{Target}/native");

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>Измеряемая программа. Правка одного тела метода: в файле Edited текст From меняется на To.</summary>
internal sealed record Subject(string Name, string Title, string? Url, string? Commit, string Project, string Assembly, string Edited, string From, string To)
{
    public static readonly Subject[] All =
    [
        new("hello", "Console, empty", null, null, ".", "hello", "Program.cs",
            "Console.WriteLine(\"Hello, World!\");", "Console.WriteLine(\"Hello, World!\");\nConsole.WriteLine(args.Length + 1);"),
        new("api", "ASP.NET Core minimal API", null, null, ".", "api", "Program.cs",
            "FirstOrDefault(a => a.Id == id)", "FirstOrDefault(a => a.Id == id && a.Title != null)"),
        new("sourcegit", "SourceGit", "https://github.com/sourcegit-scm/sourcegit", "50d7101d461be04c6871f8fbe9a2ed53c7633689", "src", "SourceGit", "ViewModels/Statistics.cs",
            "if (SelectedReport == null || author == _selectedAuthor)", "if (SelectedReport == null || author == _selectedAuthor || _isLoading)"),
    ];

    public static Subject Find(string name) => All.FirstOrDefault(s => s.Name == name) ?? throw new Refusal($"нет программы {name}, есть {string.Join(", ", All.Select(s => s.Name))}");

    public void Edit(string project, bool apply)
    {
        var file = Path.Combine(project, Edited);
        var text = File.ReadAllText(file);
        var original = text.Contains(To) ? text.Replace(To, From) : text;
        if (!original.Contains(From))
            throw new Refusal($"{file}: нет текста для правки");
        File.WriteAllText(file, apply ? original.Replace(From, To) : original);
    }
}
