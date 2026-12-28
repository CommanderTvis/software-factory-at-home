// Одна программа, собранная дважды: опубликованным NativeAOT и нашим генератором. Подключается через #:include.
#:include ../../lib/Direct.cs

using System.Diagnostics;

internal sealed class Pair(string name)
{
    private readonly string _root = Host.At($"artifacts/direct/{name}");

    private string Native => Path.Combine(_root, "project/obj/Release/net11.0/linux-x64/native");
    private string Runtime => Path.Combine(Direct.Packages, $"microsoft.netcore.app.runtime.nativeaot.linux-x64/{Direct.Version}/runtimes/linux-x64/native");

    public void Project(Dictionary<string, string> files)
    {
        string project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        foreach ((string file, string text) in files)
            File.WriteAllText(Path.Combine(project, file), text);
        File.WriteAllText(Path.Combine(project, name + ".csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <LangVersion>preview</LangVersion>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                <PublishAot>true</PublishAot>
                <InvariantGlobalization>true</InvariantGlobalization>
                <NoWarn>$(NoWarn);CA1857;CA2265;CS0162;CS8500</NoWarn>
              </PropertyGroup>
            </Project>
            """);
        // Настройки репозитория на проверочную программу не действуют.
        File.WriteAllText(Path.Combine(project, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(project, "Directory.Build.targets"), "<Project />");
        File.WriteAllText(Path.Combine(project, "Directory.Packages.props"), "<Project />");
    }

    /// <summary>Публикует стандартным NativeAOT.</summary>
    public void Stock()
    {
        Host.Run("dotnet", ["publish", .. Host.Frugal, "-noAutoResponse", "-v", "q", "-clp:ErrorsOnly", "-c", "Release", "-r", "linux-x64", "-o", Path.Combine(_root, "publish"), Path.Combine(_root, "project")]);
        File.Copy(Path.Combine(_root, "publish", name), Path.Combine(_root, "stock"), true);
    }

    /// <summary>Те же настройки компилятора, но методы собирает прямой генератор; связывается с теми же библиотеками среды.</summary>
    public void Ours()
    {
        string made = Path.Combine(_root, "ours.o"), response = Path.Combine(_root, "ours.rsp"), log = Path.Combine(_root, "ours.log");
        File.WriteAllLines(response, File.ReadLines(Path.Combine(Native, name + ".ilc.rsp")).Select(line => line.StartsWith("-o:", StringComparison.Ordinal) ? "-o:" + made : line));
        File.Delete(log);
        var clock = Stopwatch.StartNew();
        Host.Run("dotnet", [Path.Combine(Direct.Dev, "ilc.dll"), "@" + response], [("SFAH_DIRECT_JIT", "1"), ("SFAH_DIRECT_CHECK", "1"), ("SFAH_DIRECT_LOG", log)], Path.Combine(_root, "project"));
        var refused = File.ReadLines(log).Select(line => line.Split('\t')).Where(cells => cells[1] == "fallback").GroupBy(cells => cells[2]).OrderByDescending(group => group.Count()).ToArray();
        Console.WriteLine($"наш генератор: {clock.Elapsed.TotalSeconds:0.0} с, отказов {refused.Sum(group => group.Count())}");
        foreach (var group in refused.Take(20))
            Console.WriteLine($"  {group.Count()} {group.Key}");
        string[] libraries =
        [
            "libSystem.Native.a", "libSystem.Globalization.Native.a", "libSystem.IO.Compression.Native.a", "libSystem.Net.Security.Native.a", "libSystem.Security.Cryptography.Native.OpenSsl.a",
            "libbootstrapper.o", "libRuntime.WorkstationGC.a", "libeventpipe-disabled.a", "libRuntime.VxsortDisabled.a", "libstandalonegc-disabled.a", "libaotminipal.a", "libstdc++compat.a",
            "libz.a", "libbrotlienc.a", "libbrotlidec.a", "libbrotlicommon.a", "libzstd.a",
        ];
        Host.Run("clang",
        [
            made, "-o", Path.Combine(_root, "ours"), $"-Wl,--version-script={Path.Combine(Native, name + ".exports")}", "-Wl,--export-dynamic", "-Wl,-u,DotNetRuntimeContractDescriptor", "-gz=zlib", "-fuse-ld=bfd",
            .. libraries.Select(library => Path.Combine(Runtime, library)), "-g", "-Wl,--as-needed", "-pthread", "-ldl", "-lrt", "-lm", "-pie", "-Wl,-pie", "-Wl,-z,relro", "-Wl,-z,now", "-Wl,--eh-frame-hdr", "-Wl,--gc-sections",
        ]);
    }

    /// <summary>Запускает обе программы и сравнивает вывод и код выхода.</summary>
    public bool Same(params string[] arguments)
    {
        (string[] stock, int first) = Run("stock", arguments);
        (string[] ours, int second) = Run("ours", arguments);
        int different = 0;
        for (int k = 0; k < Math.Max(stock.Length, ours.Length); k++)
        {
            string a = k < stock.Length ? stock[k] : "(нет)", b = k < ours.Length ? ours[k] : "(нет)";
            if (a != b && ++different <= 60)
                Console.WriteLine($"- {a}\n+ {b}");
        }
        Console.WriteLine($"строк {stock.Length}, разных {different}, коды {first} и {second}");
        return different == 0 && first == second;
    }

    private (string[] Lines, int Code) Run(string which, string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(_root, which), arguments) { RedirectStandardOutput = true })!;
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (text.Split('\n'), process.ExitCode);
    }
}
