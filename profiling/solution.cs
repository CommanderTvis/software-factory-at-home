#!/usr/bin/env dotnet
// Сколько времени, процессора и памяти стоит ответ «компилируется ли код» на целом решении: dotnet build, стоковый компилятор
// в режиме «только ошибки», sfah check и dotnet build после sfah link. Меряется вся команда со всеми её процессами.
//
//   mise run profile:solution                               все шаги, 5 кругов
//   mise run profile:solution -- --runs 1 [шаг ...]
//   mise run profile:solution -- --ways stock-errors         повторить один способ, остальные строки таблиц остаются
//
// Шаги: subject (клон, второе рабочее дерево, командные строки стоковой сборки), handles (справляется ли sfah с решением),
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
#:include solution/Shop.cs
#:include solution/Side.cs
#:include solution/Rounds.cs
using System.Globalization;
using System.Runtime.InteropServices;

string[] steps = ["subject", "handles", "measure", "join"];

return Provenance.Run(() =>
{
    var (runs, from) = (5, 0);
    var ways = Rounds.Ways;
    var chosen = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--runs" && i + 1 < args.Length)
            runs = int.Parse(args[++i], CultureInfo.InvariantCulture);
        else if (args[i] == "--from" && i + 1 < args.Length)
            from = int.Parse(args[++i], CultureInfo.InvariantCulture) - 1;
        else if (args[i] == "--ways" && i + 1 < args.Length)
            ways = [.. args[++i].Split(',').Select(way => Rounds.Ways.Contains(way) ? way : throw new Refusal($"нет способа {way}, есть {string.Join(", ", Rounds.Ways)}"))];
        else
            chosen.Add(steps.Contains(args[i]) ? args[i] : throw new Refusal($"непонятно «{args[i]}»: нужны --runs, --from, --ways и шаги {string.Join(", ", steps)}"));
    }
    if (!OperatingSystem.IsLinux() || Linux.geteuid() != 0)
        throw new Refusal("нужны Linux и root");
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    Toolchain.BuildTool();
    foreach (var step in chosen.Count > 0 ? chosen : [.. steps])
    {
        switch (step)
        {
            case "subject":
                if (chosen.Count > 0 || !Directory.Exists(Shop.Cases))
                    Shop.Prepare();
                break;
            case "handles":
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
                Console.WriteLine(Provenance.Write(files, $"mise run profile:solution -- --runs {runs}{(ways.Length < Rounds.Ways.Length ? $" --ways {string.Join(',', ways)}" : "")}", [("nopcommerce", $"{Shop.Url}@{Shop.Commit}")],
                    [("sdk", Toolchain.Sdk), ("runs", $"{runs}"), ("projects", $"{Shop.Projects()}"), ("files", $"{Shop.Files()}"), ("edit", $"{Shop.File}: {Shop.Difference.After.Trim().Split('\n')[^1].Trim()}")], Rounds.Code, append: ways.Length < Rounds.Ways.Length));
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
