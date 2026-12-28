// Программы замера и их сборка: C# компилируется один раз, дальше ILC и компоновка идут теми же командами, что в обычной публикации.
#:include ../../lib/Direct.cs

using System.Text.Json;

/// <summary>Компилятор под замером: папка с ilc, переменные среды и изменения командной строки.</summary>
internal sealed record Variant(string Name, string Tools, (string Name, string Value)[] Environment, string[] Extra, bool Optimize = true)
{
    public static readonly Variant Stock = new("stock", Direct.Stock, [], []);

    /// <summary>По этому ключу лежит готовая программа: то же содержимое компилятора и та же команда дают ту же сборку.</summary>
    public string Key { get; } = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        $"{Host.Hash(Tools, Compiler(Tools))} {string.Join(' ', Environment)} {string.Join(' ', Extra)} {Optimize}")))[..16];

    private static IEnumerable<string> Compiler(string tools)
    {
        if (!File.Exists(Path.Combine(tools, "ilc")))
            throw new Refusal($"нет компилятора {tools}/ilc: соберите его командой mise run direct:build или назовите папку в --ilc");
        return Directory.EnumerateFiles(tools).Where(file => Path.GetFileName(file) == "ilc" || Path.GetExtension(file) is ".dll" or ".so" or ".json");
    }
}

/// <summary>Исходная программа и готовая команда компоновки.</summary>
internal sealed record Subject(string Name, string Source)
{
    public static readonly Subject Micro = new("micro", "direct/bench/micro"), Json = new("json", "direct/bench/json"), Files = new("files", "direct/bench/files"),
        Load = new("load", "direct/bench/load"), Api = new("api", "ilc/subjects/api"), Hello = new("hello", "ilc/subjects/hello");

    private const string Native = "obj/Release/net11.0/linux-x64/native/";
    private const string Final = "bin/Release/net11.0/linux-x64/native/";

    private string Project => Host.At($"artifacts/direct/bench/il/{Name}");

    /// <summary>Сборка C# и публикация обычными средствами: отсюда берутся IL, командный файл ILC и команда компоновки.</summary>
    private string Prepare()
    {
        var stamp = Project + ".stamp";
        var state = Host.Hash(Host.Root, [.. Host.Sources(Host.At(Source)), .. Host.Sources(Host.At("direct/bench/shared"))]) + Direct.Version;
        if (File.Exists(stamp) && File.ReadAllText(stamp) == state)
            return state;
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.Delete(stamp);
        Host.Delete(Project);
        Host.Copy(Host.At(Source), Project, "bin", "obj");
        var shared = Path.Combine(Path.GetDirectoryName(Project)!, "shared");
        Host.Delete(shared);
        Host.Copy(Host.At("direct/bench/shared"), shared);
        // Настройки репозитория на эти программы не действуют.
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project)!, name), "<Project/>");
        Console.Error.WriteLine($"{Name}: публикация обычным компилятором");
        var answer = Probe.Run("dotnet",
        [
            "publish", $"{Name}.csproj", "-c", "Release", "-r", "linux-x64", .. Host.Frugal, "-p:StripSymbols=false",
            "-getItem:CustomLinkerArg", "-getProperty:CppLinker", "-getProperty:PublishDir", $"-getResultOutputFile:{Project}.json",
        ], Project);
        answer.Require();
        File.WriteAllText(stamp, state);
        return state;
    }

    /// <summary>Программа, собранная этим компилятором. Символы остаются: по ним работают profile и disasm.</summary>
    public string Build(Variant variant)
    {
        var state = Prepare();
        var folder = Host.At($"artifacts/direct/bench/bin/{Name}/{state[..8]}-{variant.Key}");
        var program = Path.Combine(folder, Name);
        if (File.Exists(folder + "/done"))
            return program;
        Host.Delete(folder);
        Directory.CreateDirectory(folder);
        string Move(string text) => text.Replace(Native, folder + "/").Replace(Final, folder + "/");
        var response = File.ReadLines(Path.Combine(Project, Native, $"{Name}.ilc.rsp")).Where(line => variant.Optimize || line != "-O").Select(Move).Concat(variant.Extra);
        var file = Path.Combine(folder, "ilc.rsp");
        File.WriteAllLines(file, response);
        var ilc = Probe.Run(Path.Combine(variant.Tools, "ilc"), ["@" + file], Project, variant.Environment.Select(e => (e.Name, (string?)e.Value)), seconds: 1800);
        if (ilc.Code != 0)
            throw new Refusal($"{Name}, {variant.Name}: ILC завершился с кодом {ilc.Code}\n{Tail(ilc.Text)}");
        // Предупреждения анализа те же, что при обычной публикации. Остальное, например счёт отказов, видно сразу.
        var said = string.Join('\n', ilc.Text.Split('\n').Where(line => line.Trim().Length > 0 && !line.Contains("warning", StringComparison.Ordinal)));
        if (said.Length > 0)
            Console.Error.WriteLine($"{Name}, {variant.Name}: {Tail(said)}");
        using var link = JsonDocument.Parse(File.ReadAllText(Project + ".json"));
        var output = Path.Combine(folder, Name + ".o");
        var seconds = ilc.Seconds;
        var linking = 0.0;
        // Компилятор, который пишет готовую программу сам, компоновщика не требует.
        if (Executable(output))
        {
            File.Move(output, program);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(program, (UnixFileMode)0b111_101_101);
        }
        else
        {
            var arguments = string.Join(' ', link.RootElement.GetProperty("Items").GetProperty("CustomLinkerArg").EnumerateArray().Select(item => Move(item.GetProperty("Identity").GetString()!)));
            var linker = Probe.Run("/bin/sh", ["-c", $"{link.RootElement.GetProperty("Properties").GetProperty("CppLinker").GetString()} {arguments}"], Project);
            if (linker.Code != 0)
                throw new Refusal($"{Name}, {variant.Name}: компоновщик завершился с кодом {linker.Code}\n{Tail(linker.Text)}");
            linking = linker.Seconds;
            File.Delete(output);
        }
        if (variant == Variant.Stock && !File.ReadAllBytes(program).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Project, "bin/Release/net11.0/linux-x64/publish", Name))))
            throw new Refusal($"{Name}: наша сборка обычным компилятором отличается от dotnet publish");
        File.WriteAllText(folder + "/done", $"{Direct.Number(seconds)}\t{Direct.Number(linking)}");
        Console.Error.WriteLine($"{Name}, {variant.Name}: ILC {seconds:0.0} с, компоновка {linking:0.0} с");
        return program;
    }

    private static string Tail(string text) => string.Join('\n', text.Trim().Split('\n').TakeLast(15));

    private static bool Executable(string file)
    {
        // e_type в заголовке ELF: 1 — объектный файл, 2 и 3 — программа.
        var header = new byte[18];
        using var stream = File.OpenRead(file);
        stream.ReadExactly(header);
        return header[16] is 2 or 3;
    }

    /// <summary>Размер без символов, как в обычной публикации.</summary>
    public static long Size(string program)
    {
        var stripped = program + ".stripped";
        if (!File.Exists(stripped))
            Probe.Run("objcopy", ["--strip-debug", "--strip-unneeded", program, stripped]).Require();
        return new FileInfo(stripped).Length;
    }
}
