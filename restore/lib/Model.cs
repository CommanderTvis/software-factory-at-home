// Случайное решение для restore/mutate.cs: проекты, ссылки на настоящие пакеты и правки, которые люди и агенты делают каждый день.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>Пакеты с разным устройством: длинные цепочки, старые графы платформ, анализаторы, свои targets, нативные файлы, ref-сборки.</summary>
internal static class Pool
{
    private static readonly string[] Names =
    [
        "Newtonsoft.Json", "Serilog", "Serilog.Sinks.Console", "Serilog.AspNetCore", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging", "Microsoft.Extensions.Http.Polly",
        "Polly", "AutoMapper", "MediatR", "Dapper", "Npgsql", "Npgsql.EntityFrameworkCore.PostgreSQL", "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.SqlServer",
        "Microsoft.EntityFrameworkCore.Design", "Microsoft.EntityFrameworkCore.Sqlite", "SkiaSharp", "HarfBuzzSharp", "xunit", "xunit.runner.visualstudio", "Microsoft.NET.Test.Sdk",
        "coverlet.collector", "Moq", "NUnit", "FluentAssertions", "StackExchange.Redis", "System.Text.Json", "System.Memory", "System.Reactive", "NodaTime", "Grpc.AspNetCore",
        "Google.Protobuf", "Grpc.Tools", "AWSSDK.S3", "Azure.Storage.Blobs", "Azure.Identity", "Swashbuckle.AspNetCore", "MailKit", "BouncyCastle.Cryptography", "NLog", "log4net",
        "Microsoft.Data.SqlClient", "SQLitePCLRaw.bundle_e_sqlite3", "StyleCop.Analyzers", "Microsoft.CodeAnalysis.CSharp", "Microsoft.SourceLink.GitHub", "MinVer", "BenchmarkDotNet",
        "Avalonia", "System.Net.Http", "System.Drawing.Common", "MongoDB.Driver", "RabbitMQ.Client", "Quartz", "Hangfire.Core", "Microsoft.Extensions.Caching.Memory", "NETStandard.Library",
    ];

    /// <summary>
    /// Придуманные пакеты. У настоящих новая версия почти всегда зависит от того же, что старая, и решение редко приходится пересматривать;
    /// здесь зависимости версий друг на друга не похожи, а последняя версия часто предварительная.
    /// </summary>
    /// <param name="real">Версии настоящих пакетов: часть из них появится и в папке.</param>
    public static Dictionary<string, string[]> Invent(string folder, Dictionary<string, string[]> real)
    {
        Directory.CreateDirectory(folder);
        var random = new Random(1);
        var names = Enumerable.Range(0, 24).Select(i => $"Made.{(char)('A' + i)}").ToArray();
        string[][] lines = [["1.0.0", "1.1.0", "2.0.0"], ["1.0.0", "1.2.0", "2.0.0", "2.1.0-beta.1", "2.1.0-rc.1"], ["0.9.0", "1.0.0", "1.0.1", "1.1.0", "3.0.0-alpha"], ["1.0.0-pre.2", "1.0.0", "2.0.0", "2.0.1", "3.0.0"]];
        var versions = names.ToDictionary(n => n, _ => lines[random.Next(lines.Length)]);
        string Range(string name)
        {
            // Диапазон, который ничем не выполнить, портит всё решение: проверять в нём нечего.
            var at = random.Next(versions[name].Length);
            var version = versions[name][at];
            var hasStable = versions[name].Skip(at + 1).Any(v => !v.Contains('-'));
            return random.Next(24) switch { 0 => $"[{version}]", 1 or 2 when version != "3.0.0" => $"[{version}, 3.0.0)", 3 or 4 when hasStable => $"({version}, )", _ => version };
        }
        // Отдельный ряд случайных чисел: с ним остальные придуманные пакеты не меняются.
        var platform = new Random(2);
        // runtime.json: на какой платформе к какому пакету добавить ещё пакеты или заменить его версию.
        string Platforms(int at)
        {
            var runtimes = new[] { "any", "unix", "linux", "linux-x64", "win", "win-x64", "osx-arm64" }.Where(_ => platform.Next(3) == 0).ToDictionary(r => r, _ =>
                names.Skip(at).Take(4).Where((_, next) => next == 0 || platform.Next(3) == 0).ToDictionary(n => n, n =>
                    names.Skip(at + 1).Take(12).Where(_ => platform.Next(6) == 0).Concat(platform.Next(4) == 0 ? [n] : []).Distinct()
                        .ToDictionary(extra => extra, extra => versions[extra][platform.Next(versions[extra].Length)])));
            return System.Text.Json.JsonSerializer.Serialize(new { runtimes });
        }
        foreach (var (at, name) in names.Index())
        {
            foreach (var version in versions[name])
            {
                string Dependencies() => string.Concat(names.Skip(at + 1).Take(9).Where(_ => random.Next(4) == 0)
                    // Изредка назад: пакеты, которые зависят друг от друга по кругу, тоже бывают.
                    .Concat(at > 0 && random.Next(40) == 0 ? [names[random.Next(at)]] : [])
                    .Select(n => $"<dependency id=\"{n}\" version=\"{Range(n)}\"{(random.Next(8) == 0 ? " exclude=\"Compile\"" : "")} />"));
                string[] frameworks = random.Next(3) == 0 ? ["net8.0", "netstandard2.0"] : ["netstandard2.0"];
                Pack(name, version, frameworks, _ => Dependencies(), platform.Next(3) == 0 ? Platforms(at) : null);
            }
        }
        // Те же имя и версия, что на nuget.org, но другое содержимое: NuGet обязан взять пакет из папки.
        foreach (var name in new[] { "Dapper", "NodaTime", "MinVer", "log4net" })
            foreach (var version in real[name].Where((_, at) => at % 2 == 0))
                Pack(name, version, ["netstandard2.0"], _ => "");
        return versions;

        void Pack(string name, string version, string[] frameworks, Func<string, string> dependencies, string? platforms = null)
        {
            var nuspec = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\"><metadata><id>{name}</id><version>{version}</version>"
                + $"<authors>nobody</authors><description>made up</description><dependencies>{string.Concat(frameworks.Select(f => $"<group targetFramework=\"{f}\">{dependencies(f)}</group>"))}</dependencies></metadata></package>";
            using var archive = System.IO.Compression.ZipFile.Open(Path.Combine(folder, $"{name}.{version}.nupkg"), System.IO.Compression.ZipArchiveMode.Create);
            foreach (var (path, text) in frameworks.Select(f => ($"lib/{f}/{name}.dll", $"{name} {version} {f}")).Prepend(($"{name}.nuspec", nuspec))
                .Concat(platforms is null ? [] : [("runtime.json", platforms)]))
            {
                var entry = archive.CreateEntry(path);
                // Архив каждый раз один и тот же: его хеш попадает в файлы блокировки.
                entry.LastWriteTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(text);
            }
        }
    }

    /// <summary>Версии каждого пакета через зеркало (или напрямую, если зеркала нет): без прошлых веков, но с предварительными.</summary>
    public static Dictionary<string, string[]> Read(Mirror? mirror)
    {
        using var handler = new HttpClientHandler();
        if (mirror is not null)
        {
            mirror.Set(0, 0);
            var environment = mirror.Environment.ToDictionary(e => e.Item1, e => e.Item2);
            handler.Proxy = new WebProxy(environment["HTTPS_PROXY"]);
            // Доверять удостоверяющему центру зеркала, и только ему.
            var root = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(environment["SSL_CERT_FILE"]!);
            handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, _) =>
            {
                chain!.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                return chain.Build(certificate!);
            };
        }
        using var client = new HttpClient(handler);
        return Names.ToDictionary(n => n, n =>
        {
            var json = JsonNode.Parse(client.GetStringAsync($"https://api.nuget.org/v3-flatcontainer/{n.ToLowerInvariant()}/index.json").Result)!;
            var all = json["versions"]!.AsArray().Select(v => (string)v!).ToArray();
            string[] stable = [.. all.Where(v => !v.Contains('-')).TakeLast(25)];
            return stable.Concat(all.Where(v => v.Contains('-')).TakeLast(3)).ToArray();
        });
    }
}

internal sealed class Reference(string id, string version)
{
    public string Id { get; } = id;
    public string Version { get; set; } = version;
    public string Flags { get; set; } = "";
    public string? Framework { get; set; }
}

internal sealed class Unit(string name)
{
    public string Name { get; } = name;
    public List<string> Frameworks { get; set; } = [];
    public List<Reference> Packages { get; } = [];
    public Dictionary<string, string> Projects { get; } = [];
    public string? Runtimes { get; set; }
    public bool IsLocked { get; set; }
    public Dictionary<string, string> Properties { get; } = [];

    public Unit Copy()
    {
        var copy = new Unit(Name) { Frameworks = [.. Frameworks], Runtimes = Runtimes, IsLocked = IsLocked };
        copy.Packages.AddRange(Packages.Select(p => new Reference(p.Id, p.Version) { Flags = p.Flags, Framework = p.Framework }));
        foreach (var (name, flags) in Projects)
            copy.Projects[name] = flags;
        foreach (var (name, value) in Properties)
            copy.Properties[name] = value;
        return copy;
    }
}

internal sealed class Model
{
    private static readonly string[] Frameworks = ["net10.0", "net10.0", "net10.0", "net10.0", "net9.0", "net9.0", "net8.0", "net8.0", "net8.0", "net6.0", "netstandard2.0", "netstandard2.1", "net472", "net48", "netcoreapp3.1", "net10.0-windows7.0"];
    private static readonly string[] Flags =
    [
        "", "PrivateAssets=\"all\"", "PrivateAssets=\"compile\"", "PrivateAssets=\"none\"", "ExcludeAssets=\"runtime\"", "ExcludeAssets=\"build;analyzers\"", "IncludeAssets=\"compile\"",
        "IncludeAssets=\"runtime; build; native; contentfiles; analyzers\" PrivateAssets=\"all\"", "GeneratePathProperty=\"true\"", "NoWarn=\"NU1605;NU1608\"", "Aliases=\"other\"",
    ];
    private static readonly string[] Runtimes = ["linux-x64", "win-x64", "osx-arm64", "linux-x64;win-x64", "linux-musl-arm64"];

    private readonly Random random;
    private readonly Dictionary<string, string[]> versions;
    private List<Unit> units = [];
    private Dictionary<string, string> central = [];
    private Dictionary<string, string> common = [];
    private bool isCentral;
    private bool isStatic;
    private readonly string sdk;
    private string config = Configs[0];
    private readonly string feed;

    /// <param name="feed">Папка с придуманными пакетами: источник рядом с nuget.org.</param>
    public Model(Random random, Dictionary<string, string[]> versions, string feed)
    {
        (this.random, this.versions, this.feed) = (random, versions, feed);
        isCentral = random.Next(2) == 0;
        isStatic = random.Next(4) == 0;
        sdk = random.Next(2) == 0 ? "10.0.404" : "11.0.100";
        for (var i = random.Next(2, 6); i > 0; i--)
        {
            var unit = new Unit($"Part{units.Count + 1}");
            Retarget(unit);
            if (random.Next(4) == 0)
                unit.Runtimes = Pick(Runtimes);
            for (var j = random.Next(1, 4); j > 0; j--)
                Add(unit);
            foreach (var other in units.Where(other => Fits(unit, other) && random.Next(3) == 0))
                unit.Projects[other.Name] = "";
            units.Add(unit);
        }
        if (units.Count > 2 && random.Next(3) > 0)
            Share();
    }

    /// <summary>Проект, который получает один пакет от двух других с разными версиями и сам его не называет: кто победит, решает только правило.</summary>
    private void Share()
    {
        var top = units[^1];
        var id = Pick([.. versions.Keys]);
        var below = units.SkipLast(1).Where(u => Fits(top, u)).Take(2).ToArray();
        if (below.Length < 2)
            return;
        top.Packages.RemoveAll(p => p.Id == id);
        foreach (var unit in below)
        {
            top.Projects[unit.Name] = "";
            unit.Packages.RemoveAll(p => p.Id == id);
            unit.Packages.Add(new Reference(id, Version(id)));
        }
        central.TryAdd(id, Version(id, floats: false));
    }

    /// <summary>Возвращает, как отменить всё, что случится после этого вызова.</summary>
    public Action Remember()
    {
        var copies = units.ConvertAll(u => u.Copy());
        var (oldCentral, oldCommon, wasCentral, wasStatic, oldConfig) = (new Dictionary<string, string>(central), new Dictionary<string, string>(common), isCentral, isStatic, config);
        return () => (units, central, common, isCentral, isStatic, config) = (copies, oldCentral, oldCommon, wasCentral, wasStatic, oldConfig);
    }

    // Грубая совместимость: почти всегда ссылаемся на проект, который подходит, иначе штатный restore только и делает, что отказывает.
    private bool Fits(Unit from, Unit to) => random.Next(15) == 0 || from.Frameworks.All(f => to.Frameworks.Any(t => Fits(f, t)));

    private static bool Fits(string from, string to)
    {
        static (string Kind, double Version) Parse(string name) => name.StartsWith("netstandard", StringComparison.Ordinal) ? ("standard", double.Parse(name[11..], CultureInfo.InvariantCulture))
            : name.StartsWith("net4", StringComparison.Ordinal) ? ("framework", name == "net48" ? 480 : 472)
            : ("core", double.Parse(name.Replace("netcoreapp", "").Replace("net", "").Split('-')[0], CultureInfo.InvariantCulture));
        var (a, b) = (Parse(from), Parse(to));
        return a.Kind == b.Kind ? a.Version >= b.Version && (from.Contains('-') || !to.Contains('-')) : b.Kind == "standard" && (a.Kind == "core" || b.Version < 2.1);
    }

    private T Pick<T>(IReadOnlyList<T> list) => list[random.Next(list.Count)];

    private void Retarget(Unit unit) => unit.Frameworks = [.. Enumerable.Range(0, random.Next(3) == 0 ? 2 : 1).Select(_ => Pick(Frameworks)).Distinct()];

    private void Add(Unit unit)
    {
        var isMade = random.Next(2) == 0;
        // В настоящих решениях проекты берут одни и те же пакеты, и не всегда одной версии.
        string[] used = [.. units.SelectMany(u => u.Packages).Select(p => p.Id).Distinct()];
        var id = used.Length > 0 && random.Next(3) == 0 ? Pick(used) : Pick([.. versions.Keys.Where(n => n.StartsWith("Made.", StringComparison.Ordinal) == isMade)]);
        if (unit.Packages.Any(p => p.Id == id))
            return;
        var reference = new Reference(id, Version(id)) { Flags = random.Next(4) == 0 ? Pick(Flags) : "", Framework = unit.Frameworks.Count > 1 && random.Next(5) == 0 ? unit.Frameworks[0] : null };
        unit.Packages.Add(reference);
        central.TryAdd(id, Version(id, floats: false));
    }

    private string Version(string id, bool floats = true)
    {
        var version = Pick(versions[id]);
        var numbers = version.Split('-')[0].Split('.');
        var next = $"{int.Parse(numbers[0], CultureInfo.InvariantCulture) + 1}.0.0";
        return random.Next(floats ? 14 : 9) switch
        {
            0 => $"[{version}]",
            1 => $"[{version}, {next})",
            2 => $"[{version}, )",
            3 => numbers.Length > 1 ? $"{numbers[0]}.{numbers[1]}" : version,
            9 => $"{numbers[0]}.*",
            10 => numbers.Length > 1 ? $"{numbers[0]}.{numbers[1]}.*" : "*",
            // Предварительные версии обычно старше последней выпущенной, и общий диапазон до них не доходит.
            11 when versions[id].LastOrDefault(v => v.Contains('-')) is { } early => random.Next(4) switch
            {
                0 or 1 => "*-*",
                2 => $"{early.Split('-')[0]}-*",
                _ => $"{early.Split('-')[0]}-{early.Split('-', 2)[1].Split('.')[0]}*",
            },
            11 => $"{numbers[0]}.*-*",
            12 => $"({version}, {next}]",
            _ => version,
        };
    }

    /// <summary>Одна правка; возвращает, что сделано.</summary>
    public string Change()
    {
        while (true)
        {
            var unit = Pick(units);
            switch (random.Next(21))
            {
                case 0 or 1 or 2 or 3 or 4 when unit.Packages.Count > 0:
                    var reference = Pick(unit.Packages);
                    var version = Version(reference.Id, floats: !isCentral);
                    if (isCentral)
                        central[reference.Id] = version;
                    else
                        reference.Version = version;
                    return $"version {reference.Id} {version}";
                case 5 or 6:
                    Add(unit);
                    return $"add {unit.Packages[^1].Id} {unit.Packages[^1].Version} to {unit.Name}";
                case 7 when unit.Packages.Count > 1:
                    var removed = Pick(unit.Packages);
                    unit.Packages.Remove(removed);
                    return $"remove {removed.Id} from {unit.Name}";
                case 8 or 9 when unit.Packages.Count > 0:
                    var flagged = Pick(unit.Packages);
                    flagged.Flags = Pick(Flags);
                    return $"{flagged.Id}: {flagged.Flags}";
                case 10 or 11:
                    Retarget(unit);
                    foreach (var it in unit.Packages.Where(p => p.Framework is not null && !unit.Frameworks.Contains(p.Framework)))
                        it.Framework = null;
                    return $"frameworks of {unit.Name}: {string.Join(' ', unit.Frameworks)}";
                case 12:
                    var others = units.TakeWhile(u => u != unit).Where(other => Fits(unit, other)).ToArray();
                    if (others.Length == 0)
                        continue;
                    var other = Pick(others).Name;
                    if (!unit.Projects.Remove(other))
                        unit.Projects[other] = random.Next(3) == 0 ? "PrivateAssets=\"all\"" : "";
                    return $"project reference {unit.Name} {other}";
                case 13:
                    unit.Runtimes = unit.Runtimes is null || random.Next(2) == 0 ? Pick(Runtimes) : null;
                    return $"runtimes of {unit.Name}: {unit.Runtimes}";
                case 14:
                    isCentral = !isCentral;
                    return $"central versions: {isCentral}";
                case 15:
                    return Toggle(common, "CentralPackageTransitivePinningEnabled", "true");
                case 16:
                    config = config == Configs[0] ? Pick(Configs[1..]) : Configs[0];
                    return $"nuget.config: {(config == Configs[0] ? "usual" : config.Contains("Mapping", StringComparison.Ordinal) ? "mapping" : "sources")}";
                case 17:
                    unit.IsLocked = !unit.IsLocked;
                    return $"lock file of {unit.Name}: {unit.IsLocked}";
                case 18:
                    var (name, value) = Pick(Settings);
                    return $"{unit.Name}: {Toggle(unit.Properties, name, value)}";
                case 19:
                    var (all, set) = Pick(Settings);
                    return Toggle(common, all, set);
                case 20:
                    isStatic = !isStatic;
                    return $"static graph: {isStatic}";
                default:
                    continue;
            }
        }
    }

    private static string Toggle(Dictionary<string, string> properties, string name, string value)
    {
        if (!properties.Remove(name))
            properties[name] = value;
        return $"{name}={properties.GetValueOrDefault(name)}";
    }

    private static readonly (string, string)[] Settings =
    [
        ("TreatWarningsAsErrors", "true"), ("NuGetAuditMode", "direct"), ("NuGetAuditLevel", "critical"), ("NuGetAudit", "false"), ("NoWarn", "$(NoWarn);NU1902;NU1903"), ("WarningsAsErrors", "NU1603;NU1605"),
        ("Version", "2.3.4-beta"), ("PackageId", "Some.Other.Name"), ("AssetTargetFallback", ""), ("RestorePackagesWithLockFile", "true"), ("DisableImplicitFrameworkReferences", "true"),
        ("RestoreEnablePackagePruning", "false"), ("CentralPackageFloatingVersionsEnabled", "true"),
    ];

    private static readonly string[] Configs =
    [
        """<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/><add key="made" value="{feed}"/></packageSources></configuration>""",
        """<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/><add key="made" value="{feed}"/><add key="tools" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-tools/nuget/v3/index.json"/></packageSources></configuration>""",
        """
        <configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/><add key="made" value="{feed}"/><add key="tools" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-tools/nuget/v3/index.json"/></packageSources>
        <packageSourceMapping><packageSource key="nuget.org"><package pattern="*"/></packageSource><packageSource key="made"><package pattern="Made.*"/></packageSource><packageSource key="tools"><package pattern="Microsoft.DotNet.*"/></packageSource></packageSourceMapping></configuration>
        """,
    ];

    public void Write(string folder)
    {
        void Put(string name, string text)
        {
            var path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path) || File.ReadAllText(path) != text)
                File.WriteAllText(path, text);
        }
        Put(".git", "gitdir: elsewhere\n");
        Put("global.json", $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""");
        if (isStatic)
            Put("Directory.Solution.props", "<Project><PropertyGroup><RestoreUseStaticGraphEvaluation>true</RestoreUseStaticGraphEvaluation></PropertyGroup></Project>\n");
        else
            File.Delete(Path.Combine(folder, "Directory.Solution.props"));
        Put("All.slnx", $"<Solution>{string.Concat(units.Select(u => $"\n  <Project Path=\"{u.Name}/{u.Name}.csproj\" />"))}\n</Solution>\n");
        var properties = new StringBuilder("<Project>\n  <PropertyGroup>\n    <EnableWindowsTargeting>true</EnableWindowsTargeting>\n");
        foreach (var (name, value) in common)
            properties.Append(CultureInfo.InvariantCulture, $"    <{name}>{value}</{name}>\n");
        Put("Directory.Build.props", properties.Append("  </PropertyGroup>\n</Project>\n").ToString());
        Put("Directory.Packages.props", $"<Project>\n  <PropertyGroup><ManagePackageVersionsCentrally>{(isCentral ? "true" : "false")}</ManagePackageVersionsCentrally></PropertyGroup>\n  <ItemGroup>"
            + string.Concat(central.Select(p => $"\n    <PackageVersion Include=\"{p.Key}\" Version=\"{p.Value}\" />")) + "\n  </ItemGroup>\n</Project>\n");
        Put("nuget.config", config.Replace("{feed}", feed, StringComparison.Ordinal));
        foreach (var unit in units)
        {
            var text = new StringBuilder("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n");
            text.Append(CultureInfo.InvariantCulture, $"    <TargetFrameworks>{string.Join(';', unit.Frameworks)}</TargetFrameworks>\n");
            if (unit.Runtimes is not null)
                text.Append(CultureInfo.InvariantCulture, $"    <RuntimeIdentifiers>{unit.Runtimes}</RuntimeIdentifiers>\n");
            if (unit.IsLocked)
                text.Append("    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>\n");
            foreach (var (name, value) in unit.Properties)
                text.Append(CultureInfo.InvariantCulture, $"    <{name}>{value}</{name}>\n");
            text.Append("  </PropertyGroup>\n  <ItemGroup>\n");
            foreach (var p in unit.Packages)
            {
                var version = isCentral ? "" : $" Version=\"{p.Version}\"";
                var condition = p.Framework is null ? "" : $" Condition=\"'$(TargetFramework)' == '{p.Framework}'\"";
                text.Append(CultureInfo.InvariantCulture, $"    <PackageReference Include=\"{p.Id}\"{version} {p.Flags}{condition} />\n");
            }
            foreach (var (name, flags) in unit.Projects)
                text.Append(CultureInfo.InvariantCulture, $"    <ProjectReference Include=\"../{name}/{name}.csproj\" {flags} />\n");
            Put($"{unit.Name}/{unit.Name}.csproj", text.Append("  </ItemGroup>\n</Project>\n").ToString());
        }
    }
}
