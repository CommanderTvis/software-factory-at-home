#!/usr/bin/env dotnet
// Закрытый источник: пароль из nuget.config, из переменной окружения и от поставщика паролей NuGet, движок против штатного restore.
//
//   mise run restore:private                 таблица restore/results/private.tsv с паспортом
//   mise run restore:private -- --sfah …     проба, таблица не пишется
//
// Источник — узел private.test зеркала. Пароль не должен оказаться ни в выводе движка, ни в файлах, которые он хранит.
#:property PublishAot=false
#:include lib/Lab.cs
#:include ../scripts/lib/Options.cs

return Host.Script(() =>
{
    const string Password = "Tr0ub4dor-feed";
    var options = new Options(args, "mise run restore:private -- [--sfah программа] [--engine-only]", ["--sfah"], ["--engine-only"]);
    var program = Path.GetFullPath(options["--sfah"] ?? Host.At("target/release/sfah"));
    var engineOnly = options.Has("--engine-only");
    var provider = Host.At("artifacts/restore-tools/provider");
    Host.Run("dotnet", ["build", Host.At("restore/provider.cs"), "-v:q", "-nologo", "-o", provider, "-p:AssemblyName=nuget-plugin-probe", "-p:UseSharedCompilation=false"]);
    using var mirror = new Mirror();
    using var box = new Box("private", mirror);
    box.Clear();

    string Secret(string password) => $"""<packageSourceCredentials><feed><add key="Username" value="robot" /><add key="ClearTextPassword" value="{password}" /></feed></packageSourceCredentials>""";
    var log = Path.Combine(box.Root, "asked.txt");
    (string, string?)[] Tool(string answer) => [("NUGET_PLUGIN_PATHS", provider), ("SFAH_PROVIDER", answer)];
    (string Name, string Config, (string, string?)[] Environment, bool Works)[] cases =
    [
        ("no password at all", "", [], false),
        ("password in nuget.config", Secret(Password), [], true),
        ("password in an environment variable", "", [("NuGetPackageSourceCredentials_feed", $"Username=robot;Password={Password}")], true),
        ("credential provider, a .NET tool", "", Tool("right"), true),
        ("credential provider, a library run by dotnet", "", [("NUGET_NETCORE_PLUGIN_PATHS", Path.Combine(provider, "nuget-plugin-probe.dll")), ("SFAH_PROVIDER", "right")], true),
        ("wrong password in nuget.config, right one from the provider", Secret("old"), Tool("right"), true),
        ("provider gives an old password first", "", Tool("second"), true),
        ("provider does not know the feed", "", Tool("none"), false),
    ];
    var rows = new List<string> { "case\tstock\tengine\tresult\tasked_stock\tasked_engine" };
    var isRight = true;
    foreach (var (name, config, environment, works) in cases)
    {
        var folder = Path.Combine(box.Root, "project");
        (Answer Answer, Dictionary<string, string> Files, string[] Asked) Restore(bool isStock)
        {
            box.Clear(folder, box.Packages, box.Http, box.Home);
            Directory.CreateDirectory(folder);
            File.Delete(log);
            File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: elsewhere\n");
            File.WriteAllText(Path.Combine(folder, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(folder, "nuget.config"), $"""<configuration><packageSources><clear /><add key="feed" value="https://private.test/v3/index.json" /></packageSources>{config}</configuration>""");
            File.WriteAllText(Path.Combine(folder, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="Serilog.Sinks.File" Version="6.0.0" /><PackageReference Include="Newtonsoft.Json" Version="13.*" /></ItemGroup>
                </Project>
                """);
            (string, string?)[] all = [("SFAH_PROVIDER_LOG", log), .. environment];
            var answer = isStock ? box.Stock(folder, "App.csproj", environment: all) : box.Engine(program, folder, "App.csproj", all);
            return (answer, Lab.Outputs(folder), File.Exists(log) ? File.ReadAllLines(log) : []);
        }
        (Answer Answer, Dictionary<string, string> Files, string[] Asked) stock = engineOnly
            ? (new Answer("skipped", works ? 0 : 1, "", 0), [], [])
            : Restore(true);
        var engine = Restore(false);
        var leaks = Directory.EnumerateFiles(box.Home, "*", SearchOption.AllDirectories).Count(f => File.ReadAllText(f).Contains(Password, StringComparison.Ordinal))
            + (engine.Answer.Text.Contains(Password, StringComparison.Ordinal) ? 1 : 0);
        var result = leaks > 0 ? "password leaked"
            : !engineOnly && stock.Answer.Code == 0 != works ? "stock surprised"
            : engine.Answer.Code == 0 != works ? "wrong"
            : !engineOnly && works && Difference.Of(stock.Files, engine.Files) is not { IsEqual: true } ? "different"
            : "ok";
        isRight &= result == "ok";
        rows.Add($"{name}\t{(stock.Answer.Code == 0 ? "restored" : "failed")}\t{(engine.Answer.Code == 0 ? "restored" : "handed over")}\t{result}\t{stock.Asked.Length}\t{engine.Asked.Length}");
        Console.WriteLine(rows[^1]);
        if (result != "ok")
            Console.WriteLine($"{stock.Answer.Text}\n{engine.Answer.Text}\n{string.Join('\n', stock.Asked)}\n--\n{string.Join('\n', engine.Asked)}");
    }
    if (!isRight)
        throw new Refusal("вход в закрытый источник работает не так, как у NuGet");
    if (args.Length > 0)
        return;
    var table = Host.At("restore/results/private.tsv");
    File.WriteAllLines(table, rows);
    Provenance.Write([table], "mise run restore:private", [], [("sdk", Host.Output("dotnet", "--version").Trim())], [.. Lab.Code, "restore/private.cs", "restore/provider.cs"]);
});
