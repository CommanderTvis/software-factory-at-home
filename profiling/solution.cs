#!/usr/bin/env dotnet
// Сколько времени, процессора и памяти стоит ответ «компилируется ли код» на целом решении: dotnet build, стоковый компилятор
// в режиме «только ошибки», sfah check и dotnet build после sfah link. Меряется вся команда со всеми её процессами.
//
//   mise run profile:solution                               все шаги, 5 кругов, nopCommerce
//   mise run profile:solution -- --project osu --runs 1 [шаг ...]   проекты и правки: solution/Projects.cs, меньше 5 кругов — пробный прогон
//   mise run profile:solution -- --ways stock-errors         повторить один способ, остальные строки таблиц остаются
//   mise run profile:solution -- --pair nopcommerce,wasabi --runs 3   два решения в одном демоне против суммы, после шага subject каждого
//
// Шаги: subject (клон, второе рабочее дерево, командные строки стоковой сборки), handles (справляются ли с решением sfah и скрипт «только ошибки»),
// measure (замер), join (таблицы и паспорт). Нужны Linux, root, cgroup v1 cpuacct и 16 ГБ памяти.
#:property PublishAot=false
#:property AllowUnsafeBlocks=true
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include lib/Shell.cs
#:include lib/Table.cs
#:include lib/Toolchain.cs
#:include areas/Study.cs
#:include areas/Marks.cs
#:include areas/Monitor.cs
#:include areas/Session.cs
#:include areas/Subject.cs
#:include areas/Join.cs
#:include areas/NoEmitHost.cs
#:include solution/Projects.cs
#:include solution/Kit.cs
#:include solution/Shop.cs
#:include solution/Side.cs
#:include solution/Rounds.cs
#:include solution/Pair.cs
using System.Globalization;
using System.Runtime.InteropServices;

string[] steps = ["subject", "handles", "measure", "join"];

return Provenance.Run(() =>
{
    var (runs, from) = (5, 0);
    var ways = Rounds.Ways;
    var chosen = new List<string>();
    string[]? pair = null;
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--runs" && i + 1 < args.Length)
            runs = int.Parse(args[++i], CultureInfo.InvariantCulture);
        else if (args[i] == "--from" && i + 1 < args.Length)
            from = int.Parse(args[++i], CultureInfo.InvariantCulture) - 1;
        else if (args[i] == "--project" && i + 1 < args.Length)
            Shop.Use(args[++i]);
        else if (args[i] == "--pair" && i + 1 < args.Length)
            pair = args[++i].Split(',') is [var one, var two] ? [Project.Find(one).Name, Project.Find(two).Name] : throw new Refusal("--pair берёт два проекта через запятую");
        else if (args[i] == "--ways" && i + 1 < args.Length)
            ways = [.. args[++i].Split(',').Select(way => Rounds.Ways.Contains(way) ? way : throw new Refusal($"нет способа {way}, есть {string.Join(", ", Rounds.Ways)}"))];
        else
            chosen.Add(steps.Contains(args[i]) ? args[i] : throw new Refusal($"непонятно «{args[i]}»: нужны --project, --pair, --runs, --from, --ways и шаги {string.Join(", ", steps)}"));
    }
    if (!OperatingSystem.IsLinux() || Linux.geteuid() != 0)
        throw new Refusal("нужны Linux и root");
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    if (pair is not null)
    {
        Console.WriteLine(Pair.Measure(pair, runs));
        return;
    }
    Kit.Build(Shop.Project.Sdk);
    foreach (var step in chosen.Count > 0 ? chosen : [.. steps])
    {
        switch (step)
        {
            case "subject":
                if (chosen.Count > 0 || !Directory.Exists(Shop.Cases))
                    Shop.Prepare();
                break;
            case "handles":
                Rounds.HandlesStock();
                Rounds.Handles();
                break;
            case "measure":
                if (from == 0)
                    RememberCode();
                else
                    CheckCode();
                for (var run = from; run < runs; run++)
                    Rounds.Run(run, ways);
                break;
            case "join":
                CheckCode();
                var files = Rounds.Write(runs, ways);
                Console.WriteLine(Provenance.Write(files, $"mise run profile:solution -- --project {Shop.Project.Name} --runs {runs}{(ways.Length < Rounds.Ways.Length ? $" --ways {string.Join(',', ways)}" : "")}", [(Shop.Project.Name, $"{Shop.Project.Url}@{Shop.Project.Commit}")],
                    [("stage", runs < Rounds.Final ? "pilot" : "final"), ("sdk", Shop.Project.Sdk), ("runs", $"{runs}"), ("solution", Shop.Project.Solution), .. Shop.Size(), ("edit", $"{Shop.Project.File}: {Shop.Project.Difference.After.Trim().Split('\n')[^1].Trim()}")], Rounds.Code, append: ways.Length < Rounds.Ways.Length));
                break;
        }
    }

    static void Stop(PosixSignalContext context)
    {
        Side.Abort();
        Environment.Exit(130);
    }
});

static string CodeFile() => Path.Combine(Shop.Base, "runs", "code");

static string CodeNow() => string.Concat(Rounds.Code.Select(path => $"{path} {Shell.Output("git", ["-C", Toolchain.Repo, "rev-parse", $"HEAD:{path}"])}"));

static void RememberCode()
{
    if (Shell.Output("git", ["-C", Toolchain.Repo, "status", "--porcelain", "--", .. Rounds.Code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Directory.CreateDirectory(Path.GetDirectoryName(CodeFile())!);
    File.WriteAllText(CodeFile(), CodeNow());
}

static void CheckCode()
{
    if (!File.Exists(CodeFile()) || File.ReadAllText(CodeFile()) != CodeNow())
        throw new Refusal("код изменился после прогонов, нужен новый замер: шаг measure");
}
