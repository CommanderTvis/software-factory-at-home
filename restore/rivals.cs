#!/usr/bin/env dotnet
// uv и Bun в тех же четырёх случаях, что и restore, на той же машине и через то же зеркало. Linux (cgroup v1 и root или дерево процессов, см. lib/Cage.cs), uv и bun в PATH.
//
//   mise run restore:rivals                                   таблица restore/results/rivals.tsv с паспортом
//   mise run restore:rivals -- --tool uv --case empty --runs 1    проба, таблица не пишется
//
// Списки пакетов — restore/rivals: примерно столько же пакетов и байтов, сколько у самых больших решений из restore/changes.tsv.
// Случаи: unchanged — всё на месте; worktree — новая папка с файлом блокировки, все пакеты на машине; changed — изменена версия одного пакета,
// новой нет на машине; empty — пустой кэш и нет файла блокировки, версии решаются заново, как у restore; empty-lock — пустой кэш, но версии известны.
// Сценарии установки пакетов не запускаются: restore таких не знает.
#:property PublishAot=false
#:include lib/Lab.cs
#:include lib/Cage.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run restore:rivals -- [--tool uv|bun]... [--case имя]... [--runs 5]", ["--tool", "--case", "--runs"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    Rival[] all =
    [
        new("uv", ["sync", "--no-progress"], ["pyproject.toml"], "uv.lock", ".venv", "scipy==1.18.1", "scipy==1.18.0", ".whl"),
        new("bun", ["install", "--ignore-scripts", "--no-progress", "--os=*", "--cpu=*"], ["package.json"], "bun.lock", "node_modules", "\"typescript\": \"5.9.3\"", "\"typescript\": \"5.9.2\"", ".tgz"),
    ];
    var chosen = all.Where(r => options.All("--tool").Length == 0 || options.All("--tool").Contains(r.Name)).ToArray();
    using var mirror = new Mirror();
    using var cage = new Cage();
    var rows = new List<string>();
    foreach (var rival in chosen)
        new Race(rival, mirror, cage, runs, rows).Run(options.All("--case"));
    if (args.Length > 0)
        return;
    var table = Host.At("restore/results/rivals.tsv");
    File.WriteAllLines(table, ["tool\tcase\tmbit\trun\tseconds\tcpu_seconds\tpeak_mb\trequests\tbytes\tarchives\tpackages\tfiles\tunpacked_bytes", .. rows]);
    Provenance.Write([table], "mise run restore:rivals", [("pypi.org, registry.npmjs.org", "package versions as restore/mirror.cs recorded them")],
        [("runs", $"{runs}"), ("network", $"restore/mirror.cs on the same machine, {Race.Latency} ms to each answer, speed in the table"), ("memory_limit_gb", cage.MemoryLimit), ("accounting", cage.Accounting),
         .. chosen.Select(r => (r.Name, Host.Output(r.Name, "--version").Trim()))],
        ["restore/lib", "restore/mirror.cs", "restore/rivals.cs", "restore/rivals"]);
});

/// <param name="Lock">Файл блокировки, который программа пишет и читает.</param>
/// <param name="Installed">Куда ставятся пакеты проекта.</param>
internal sealed record Rival(string Name, string[] Install, string[] Files, string Lock, string Installed, string From, string To, string Archive);

internal sealed class Race(Rival rival, Mirror mirror, Cage cage, int runs, List<string> rows)
{
    public const int Latency = 20;
    private readonly Box box = new($"rival-{rival.Name}", mirror);

    private string Cache => Path.Combine(box.Root, "cache");

    public void Run(string[] cases)
    {
        bool Is(string name) => cases.Length == 0 || cases.Contains(name);
        box.Clear();
        mirror.Set(0, 0);
        // Сначала всё попадает в зеркало, и в замерах оно интернет уже не спрашивает.
        var main = Fresh("main", hasLock: false);
        Install(main).Require();
        var file = Path.Combine(main, rival.Files[0]);
        var old = File.ReadAllText(file);
        var changed = old.Replace(rival.From, rival.To, StringComparison.Ordinal);
        if (changed == old)
            throw new Refusal($"{file}: нет {rival.From}");
        var locked = File.ReadAllText(Path.Combine(main, rival.Lock));
        if (Is("unchanged"))
            Series("unchanged", 300, () => main);
        if (Is("worktree"))
            Series("worktree", 300, () => Fresh("copy", hasLock: true, locked));
        if (Is("changed"))
        {
            // Новая версия не должна остаться в кэше ни от прошлого запуска, ни от этого: кэш каждый раз прежний.
            var kept = Path.Combine(box.Root, "kept");
            var copyFlag = OperatingSystem.IsMacOS() ? "-cR" : "-al";
            box.Clear(kept);
            Host.Run("cp", [copyFlag, Cache, kept]);
            Series("changed", 300, () =>
            {
                box.Clear(Cache);
                Host.Run("cp", [copyFlag, kept, Cache]);
                var folder = Fresh("copy", hasLock: true, locked);
                mirror.Set(0, 0);
                Install(folder).Require();
                mirror.Set(300, Latency);
                File.WriteAllText(Path.Combine(folder, rival.Files[0]), changed);
                return folder;
            });
            box.Clear(kept);
        }
        foreach (var name in new[] { "empty", "empty-lock" }.Where(Is))
        {
            foreach (var speed in new[] { 100, 300, 1000, 0 })
            {
                Series(name, speed, () =>
                {
                    box.Clear(Cache);
                    return Fresh("copy", name == "empty-lock", locked);
                }, speed == 300 ? runs : Math.Min(runs, 3));
            }
        }
        box.Clear();
    }

    private void Series(string name, int speed, Func<string> before, int? times = null)
    {
        for (var run = 0; run <= (times ?? runs); run++)
        {
            mirror.Set(speed, Latency);
            var folder = before();
            mirror.Requests();
            var (answer, cpu, peak) = cage.Measure(() => Install(folder));
            answer.Require();
            var requests = mirror.Requests();
            var isEmpty = name.StartsWith("empty", StringComparison.Ordinal);
            var (files, bytes) = run == 0 && isEmpty ? Size(Path.Combine(folder, rival.Installed)) : (0, 0);
            var row = string.Create(CultureInfo.InvariantCulture, $"{rival.Name}\t{name}\t{speed}\t{run}\t{answer.Seconds:F3}\t{cpu:F2}\t{peak}\t{requests.Length}\t{requests.Sum(r => r.Bytes)}\t{requests.Count(r => r.Bytes > 0 && r.Path.EndsWith(rival.Archive, StringComparison.Ordinal))}\t{Packages(folder)}\t{files}\t{bytes}");
            rows.Add(row);
            Console.WriteLine(row);
        }
    }

    private string Fresh(string name, bool hasLock, string? locked = null)
    {
        var folder = Path.Combine(box.Root, name);
        box.Clear(folder);
        Directory.CreateDirectory(folder);
        foreach (var file in rival.Files)
            File.Copy(Host.At($"restore/rivals/{file}"), Path.Combine(folder, file));
        if (hasLock)
            File.WriteAllText(Path.Combine(folder, rival.Lock), locked);
        return folder;
    }

    private int Packages(string folder) => rival.Name == "uv"
        ? Directory.EnumerateDirectories(Path.Combine(folder, rival.Installed), "*.dist-info", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Count()
        // Пакет — папка с package.json прямо в node_modules или в папке @области; внутри пакетов такие файлы бывают и сами по себе.
        : Directory.EnumerateFiles(Path.Combine(folder, rival.Installed), "package.json", SearchOption.AllDirectories)
            .Count(f => Path.GetDirectoryName(f)!.Split('/') is [.., "node_modules", _] or [.., "node_modules", ['@', ..], _]);

    private static (int, long) Size(string folder)
    {
        var files = new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToArray();
        return (files.Length, files.Sum(f => f.Length));
    }

    private Answer Install(string folder)
    {
        var certificate = mirror.Environment.First(e => e.Item1 == "SSL_CERT_FILE").Item2;
        // Настройки, с которыми uv и bun живут в облачной машине, замеру мешают: другой прокси, экономия памяти вместо скорости.
        string[] foreign = [.. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("npm_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("UV_", StringComparison.Ordinal) || k == "BUN_OPTIONS")];
        return Probe.Run(rival.Name, rival.Install, folder,
        [
            .. foreign.Select(k => (k, (string?)null)), .. mirror.Environment, ("UV_CACHE_DIR", Cache), ("UV_PYTHON_DOWNLOADS", "never"), ("BUN_INSTALL_CACHE_DIR", Cache), ("NODE_EXTRA_CA_CERTS", certificate),
        ], 900);
    }
}
