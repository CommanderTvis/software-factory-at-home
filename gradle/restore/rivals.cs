#!/usr/bin/env dotnet
// Те же четыре случая у uv и Bun через то же зеркало: это планка для Gradle, в пакетах и мегабайтах за секунду.
//
//   mise run gradle:restore:rivals                       таблица gradle/restore/results/rivals.tsv с паспортом
//   mise run gradle:restore:rivals -- --online --runs 1  наполнить зеркало; таблица не пишется
//
// unchanged и worktree идут с файлом блокировки, как в обычном репозитории. empty — без него, как у проектов Gradle, empty-locked — с ним.
#:property PublishAot=false
#:include lib/Lab.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:restore:rivals -- [--runs 5] [--mbit 1000] [--online]", ["--runs", "--mbit"], ["--online"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var mbit = int.Parse(options["--mbit"] ?? "1000", CultureInfo.InvariantCulture);
    using var mirror = new Mirror(isOffline: !options.Has("--online"));
    using var box = new Box();
    List<string> rows = ["tool\tcase\tmbit\trun\tseconds\tcpu_s\trequests\tbytes\tpackages"];
    foreach (var rival in Rival.All)
        rival.Run(mirror, box, runs, mbit, rows);
    if (options.Has("--online"))
        return;
    var file = Host.At("gradle/restore/results/rivals.tsv");
    File.WriteAllLines(file, rows);
    Provenance.Write([file], "mise run gradle:restore:rivals", Rival.All.Select(r => (r.Name, r.Version)),
        [("runs", $"{runs}"), ("network", $"gradle/restore/mirror.cs on the same machine, {mbit} Mbit/s, 20 ms to each answer")],
        ["gradle/restore/rivals.cs", "gradle/restore/rivals", "gradle/restore/mirror.cs", "gradle/restore/lib"]);
});

/// <param name="Lock">Файл блокировки.</param>
/// <param name="Installed">Папка установленных пакетов в worktree.</param>
internal sealed record Rival(string Name, string Program, string[] Arguments, string Manifest, string Lock, string Installed, string From, string To, Func<string, int> Count)
{
    private static string Tool(string name) => Environment.GetEnvironmentVariable("PATH")!.Split(':').Select(p => Path.Combine(p, name)).First(File.Exists);

    public static readonly Rival[] All =
    [
        new("uv", Tool("uv"), ["sync", "--no-progress"], "pyproject.toml", "uv.lock", ".venv", "hypothesis==6.100.0", "hypothesis==6.100.1",
            folder => Directory.EnumerateDirectories(Path.Combine(folder, ".venv"), "*.dist-info", SearchOption.AllDirectories).Count()),
        new("bun", Tool("bun"), ["install", "--no-progress", "--ignore-scripts"], "package.json", "bun.lock", "node_modules", "\"4.17.20\"", "\"4.17.21\"",
            folder => Directory.EnumerateFiles(Path.Combine(folder, "node_modules"), "package.json", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Count(f => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(f))) is "node_modules" || Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(f)))!.StartsWith('@'))),
    ];

    public string Version => Probe.Run(Program, ["--version"]).Require().Trim();

    private string Cache => Path.Combine(Lab.Root, "rivals", Name + "-cache");

    private string Folder(string name)
    {
        var folder = Path.Combine(Lab.Root, "rivals", $"{Name}-{name}");
        Host.Delete(folder);
        Host.Copy(Host.At($"gradle/restore/rivals/{Name}"), folder);
        return folder;
    }

    public void Run(Mirror mirror, Box box, int runs, int mbit, List<string> rows)
    {
        // Зависимости правки зеркало должно знать до замера.
        mirror.Set(0, 0);
        Host.Delete(Cache);
        var main = Folder("main");
        Sync(box, main);
        var locked = Path.Combine(Lab.Root, "rivals", $"{Name}.lock");
        File.Copy(Path.Combine(main, Lock), locked, overwrite: true);
        void Edit(string folder) => File.WriteAllText(Path.Combine(folder, Manifest), File.ReadAllText(Path.Combine(folder, Manifest)).Replace(From, To, StringComparison.Ordinal));
        string Copy(string name)
        {
            var folder = Folder(name);
            File.Copy(locked, Path.Combine(folder, Lock));
            return folder;
        }
        void Measure(string name, int run, string folder)
        {
            mirror.Set(mbit, 20);
            mirror.Stats();
            var outcome = Sync(box, folder);
            var (requests, bytes, gaps) = mirror.Stats();
            if (gaps.Length > 0 && !mirror.IsOnline)
                throw new Refusal($"зеркало не ответило на {gaps.Length} адресов, заполните его заходом с --online: {string.Join(' ', gaps.Take(5))}");
            mirror.Set(0, 0);
            rows.Add(string.Create(CultureInfo.InvariantCulture, $"{Name}\t{name}\t{mbit}\t{run}\t{outcome.Seconds:0.000}\t{outcome.Cpu:0.000}\t{requests}\t{bytes}\t{Count(folder)}"));
            Console.WriteLine(rows[^1]);
        }
        for (var run = 1; run <= runs; run++)
        {
            Host.Delete(Cache);
            Measure("empty", run, Folder("empty"));
            Host.Delete(Cache);
            Measure("empty-locked", run, Copy("empty"));
            // Кэш полон, но новой версии в нём нет.
            var changed = Copy("changed");
            Sync(box, changed);
            Edit(changed);
            Measure("changed", run, changed);
            Measure("unchanged", run, main);
            Measure("worktree", run, Copy("new"));
        }
    }

    private Outcome Sync(Box box, string folder)
    {
        var proxy = $"http://127.0.0.1:{Mirror.Port}";
        var authority = Path.Combine(Lab.Root, "mirror", $"authority-{Mirror.Port}.pem");
        var outcome = box.Run(new Command(Program, Arguments, folder,
            [("HTTPS_PROXY", proxy), ("SSL_CERT_FILE", authority), ("NODE_EXTRA_CA_CERTS", authority), ("UV_CACHE_DIR", Cache), ("BUN_INSTALL_CACHE_DIR", Cache), ("UV_PYTHON_DOWNLOADS", "never")]));
        return outcome.Codes[0] == 0 ? outcome : throw new Refusal($"{Name}: код {outcome.Codes[0]}\n{outcome.Outputs[0]}");
    }
}
