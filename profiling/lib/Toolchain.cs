// Что нужно замерам до начала: SDK, инструмент memprofile, перехват командных строк csc, варианты Roslyn.
// Ни одна сборка здесь не оставляет после себя серверов компиляции и узлов MSBuild: они заняли бы память и ядра во время замера.
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

internal static class Toolchain
{
    public const string Sdk = "11.0.100";

    public static readonly string Repo = Provenance.Root;
    public static readonly string Work = Path.Combine(Repo, "artifacts/profiling");
    public static readonly string Tool = Path.Combine(Work, "tool/memprofile.dll");
    public static readonly string RoslynSource = Path.Combine(Repo, ".roslyn", Sdk);
    public static readonly string Prepared = Path.Combine(Repo, $"artifacts/obj/roslyn-{Sdk}");
    public static readonly string[] Quiet = ["-nodeReuse:false", "-p:UseSharedCompilation=false", "-v", "q", "-c", "Release"];

    private static readonly Lazy<string> s_dotnet = new(() =>
        Regex.Match(Shell.Output("dotnet", ["--list-sdks"]), $@"^{Regex.Escape(Sdk)} \[(.*)\]", RegexOptions.Multiline) is { Success: true } found
            ? Path.GetDirectoryName(found.Groups[1].Value)! : throw new Refusal($"нет SDK {Sdk}: mise install"));

    public static string SdkFolder => Path.Combine(s_dotnet.Value, "sdk", Sdk);
    public static string Stock => Path.Combine(SdkFolder, "Roslyn/bincore");
    public static string Runtime => Newest("shared/Microsoft.NETCore.App");
    public static string ReferencePack => Path.Combine(Newest("packs/Microsoft.NETCore.App.Ref"), "ref/net11.0");

    private static string Newest(string folder) => Directory.GetDirectories(Path.Combine(s_dotnet.Value, folder), "11.*").Order(StringComparer.Ordinal).Last();

    // mise может не быть в PATH, а scripts/mise есть в репозитории.
    private static string Mise => Path.Combine(Repo, OperatingSystem.IsWindows() ? "scripts/mise.cmd" : "scripts/mise");

    /// <summary>Исходники Roslyn и сгенерированные файлы. Их готовят задачи проекта.</summary>
    public static void PrepareRoslyn()
    {
        if (!Directory.Exists(RoslynSource))
            Shell.Run(Mise, ["run", "roslyn:fetch"], Repo);
        if (!Directory.Exists(Prepared))
            Shell.Run(Mise, ["run", "build:roslyn", Sdk], Repo);
    }

    /// <summary>Инструмент профиля. Внутренний API берётся у стокового компилятора SDK.</summary>
    public static void BuildTool()
    {
        var publicized = Path.Combine(Work, "publicized");
        Shell.Run("dotnet", ["build", "-m:1", .. Quiet, "worker/publicize", "-o", "artifacts/publicize"], Repo);
        Shell.Run("dotnet", ["artifacts/publicize/publicize.dll", publicized, Path.Combine(Stock, "Microsoft.CodeAnalysis.dll"), Path.Combine(Stock, "Microsoft.CodeAnalysis.CSharp.dll")], Repo);
        Shell.Run("dotnet", ["build", "-m:1", .. Quiet, "profiling/tool/MemProfile.csproj", $"-p:PublicizedDir={publicized}", $"-p:BaseIntermediateOutputPath={Work}/obj/tool/", "-o", Path.Combine(Work, "tool")], Repo);
        if (OperatingSystem.IsLinux())
            Shell.Run("cc", ["-O2", "-shared", "-fPIC", "-o", Path.Combine(Work, "tool/libtouch.so"), "profiling/tool/touch.c", "-ldl"], Repo);
    }

    /// <summary>Собирает проект стоковым csc и сохраняет командные строки всех компиляций в папку <paramref name="capture"/>.</summary>
    public static void BuildAndCapture(string capture, string cwd, string project, string log, params string[] options)
    {
        var wrapper = Path.Combine(Work, "bin/capture-csc");
        // Файл с кодом dotnet собирает сам, и -nodeReuse он при этом не понимает.
        Shell.Run("dotnet", ["build", "profiling/capture-csc.cs", "-p:UseSharedCompilation=false", "-v", "q", "-c", "Release", "-o", wrapper], Repo, [("MSBUILDDISABLENODEREUSE", "1")]);
        Shell.Delete(capture);
        Directory.CreateDirectory(capture);
        // Полная пересборка: иначе проект, собранный раньше, не вызовет компилятор.
        Shell.Run("dotnet", ["build", "--no-incremental", .. options.Contains("-c") ? Quiet[..^2] : Quiet, $"-p:CscToolPath={wrapper}", $"-p:CscToolExe=capture-csc{(OperatingSystem.IsWindows() ? ".exe" : "")}", project, .. options], cwd,
            [("PROFILE_CSC", Path.Combine(Stock, "csc.dll")), ("PROFILE_CAPTURE", capture), ("DOTNET_ROOT", s_dotnet.Value)], log);
    }

    /// <summary>Проект чужого репозитория на закреплённом коммите.</summary>
    public static void Checkout(string folder, string url, string commit)
    {
        if (Directory.Exists(Path.Combine(folder, ".git")) && Shell.Capture("git", ["-C", folder, "rev-parse", "HEAD"]).Output.Trim() == commit)
            return;
        Shell.Delete(folder);
        Shell.Run("git", ["init", "-q", folder]);
        Shell.Run("git", ["-C", folder, "fetch", "-q", "--depth", "1", url, commit]);
        Shell.Run("git", ["-C", folder, "checkout", "-q", "FETCH_HEAD"]);
    }

    /// <summary>Строка subjects.txt: адрес, коммит, проект, дополнительные аргументы сборки.</summary>
    public static (string Url, string Commit, string Project, string[] Options) Subject(string name)
    {
        var fields = File.ReadLines(Path.Combine(Repo, "profiling/subjects.txt")).First(line => line.StartsWith(name + " ", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (fields[1], fields[2], fields[3], fields[4..]);
    }

    /// <summary>Коммит dotnet/dotnet, из которого собран компилятор этого SDK.</summary>
    public static string RoslynCommit => File.ReadLines(Path.Combine(Repo, "roslyn/versions.txt")).First(line => line.StartsWith(Sdk, StringComparison.Ordinal)).Split(' ')[1];

    /// <summary>
    /// Вариант Roslyn: стоковые исходники и патчи из profiling/patches. Папка компилятора из SDK копируется, две сборки в ней заменяются.
    /// Сборки проходят через crossgen2, как в SDK: иначе память JIT исказит сравнение.
    /// </summary>
    public static void BuildVariant(string variant, params string[] patches)
    {
        PrepareRoslyn();
        var source = Path.Combine(Work, "variant-src");
        if (!Directory.Exists(Path.Combine(source, ".git")))
            Shell.Copy(RoslynSource, source);
        Shell.Run("git", ["-C", source, "reset", "-q", "--hard"]);
        Shell.Run("git", ["-C", source, "clean", "-fdq"]);
        foreach (var patch in patches)
            Shell.Run("git", ["-C", source, "apply", Path.Combine(Repo, "profiling/patches", patch)]);

        var output = Path.Combine(Work, "build", variant);
        Shell.Delete(output);
        Shell.Run("dotnet", ["build", "-m:1", "-noAutoResponse", .. Quiet, Path.Combine(source, "src/roslyn/src/Compilers/CSharp/Portable/Microsoft.CodeAnalysis.CSharp.csproj"),
            .. RoslynProperties, $"-p:CompilerObj={Work}/obj/variant", "-o", output], Repo);

        var target = Path.Combine(Work, "roslyn", variant);
        Shell.Delete(target);
        Shell.Copy(Stock, target, follow: true);
        var (program, prefix) = Crossgen();
        foreach (var name in new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" })
        {
            File.Delete(Path.Combine(target, name + ".dll"));
            Shell.Output(program, [.. prefix, Path.Combine(output, name + ".dll"), "-o", Path.Combine(target, name + ".dll"), "-r", $"{Runtime}/*.dll", "-r", $"{output}/*.dll",
                "--targetos", PlatformName, "--targetarch", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), "-O"]);
        }
        Console.WriteLine($"вариант {variant}: {target}");
    }

    /// <summary>Свойства сборки компилятора вне его репозитория.</summary>
    public static string[] RoslynProperties =>
        [$"-p:DirectoryBuildPropsPath={Repo}/roslyn/build/Compiler.props", $"-p:DirectoryBuildTargetsPath={Repo}/roslyn/build/Compiler.targets",
         "-p:ImportDirectoryPackagesProps=false", "-p:TargetFrameworks=net10.0", "-p:DotNetBuildSourceOnly=true", $"-p:PreparedDir={Prepared}"];

    private static string PlatformName => OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsWindows() ? "win" : "linux";

    private static (string Program, string[] Prefix) Crossgen()
    {
        var version = Path.GetFileName(Runtime);
        var folder = Path.Combine(Work, "crossgen", version);
        var tools = Path.Combine(folder, "tools");
        if (!Directory.Exists(tools))
        {
            var package = $"microsoft.netcore.app.crossgen2.{PlatformName}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
            Directory.CreateDirectory(folder);
            using var client = new HttpClient();
            using var content = client.GetStreamAsync($"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{package}.{version}.nupkg").GetAwaiter().GetResult();
            using var memory = new MemoryStream();
            content.CopyTo(memory);
            System.IO.Compression.ZipFile.ExtractToDirectory(memory, folder);
        }
        var library = Path.Combine(tools, "crossgen2.dll");
        if (File.Exists(library))
            return ("dotnet", ["exec", library]);
        var program = Path.Combine(tools, "crossgen2");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute);
        return (program, []);
    }
}
