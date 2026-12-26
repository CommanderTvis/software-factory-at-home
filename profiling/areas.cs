#!/usr/bin/env dotnet
// Чем занята память компилятора по ходу компиляции: сток, сток в worktree и воркер sfah.
//
//   mise run profile:areas                                          все ряды из areas/Study.cs, несколько часов
//   mise run profile:areas -- --subject roslyn --edit body [шаг ...]
//
// Шаги: subject (подготовить проект), measure (время и память без помех), snapshot (снимки кучи), live (сверка живого
// с полной сборкой мусора), join (таблицы и паспорт). Без шагов выполняются все, а готовый проект не собирается заново.
// Нужны Linux, root, 16 ГБ памяти и около 30 ГБ диска. Метод описан в profiling/AREAS.md, его строит areas-doc.cs.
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
#:include areas/Agents.cs
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

string[] steps = ["subject", "measure", "snapshot", "live", "join"];

return Provenance.Run(() =>
{
    var options = new Dictionary<string, string>();
    var chosen = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] is "--subject" or "--edit" or "--groups" or "--runs" or "--shots" or "--parallel" or "--from" && i + 1 < args.Length)
            options[args[i]] = args[++i];
        else
            chosen.Add(steps.Contains(args[i]) ? args[i] : throw new Refusal($"непонятно «{args[i]}»: нужны --subject, --edit, --groups, --runs, --shots, --parallel, --from и шаги {string.Join(", ", steps)}"));
    }
    if (!OperatingSystem.IsLinux() || Linux.geteuid() != 0)
        throw new Refusal("нужны Linux и root");
    int Number(string name, int fallback) => options.TryGetValue(name, out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;
    var series = Study.All.Where(s => s.Subject == options.GetValueOrDefault("--subject", s.Subject) && s.Edit == options.GetValueOrDefault("--edit", s.Edit)).ToList();
    if (series.Count == 0 && options.TryGetValue("--subject", out var subject) && options.TryGetValue("--edit", out var edit) && Study.Edits.ContainsKey((subject, edit)))
        series.Add((subject, edit, [.. Study.Scenarios.Keys], 5));
    if (options.GetValueOrDefault("--edit", "agents") == "agents")
        series.AddRange(Study.AgentEdits.Keys.Select(k => k.Subject).Distinct().Where(name => name == options.GetValueOrDefault("--subject", name)).Select(name => (name, "agents", Array.Empty<string>(), 5)));
    if (series.Count == 0)
        throw new Refusal($"нет такого ряда, есть {string.Join(", ", Study.Edits.Keys.Select(k => $"{k.Subject}-{k.Name}"))}");

    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    Toolchain.BuildTool();
    foreach (var (name, change, groups, runs) in series)
    {
        var one = new Series(name, change, options.TryGetValue("--groups", out var list) ? list.Split(',') : groups, Number("--runs", runs), Number("--shots", 10), Number("--parallel", 3));
        foreach (var step in chosen.Count > 0 ? chosen : [.. steps])
            Step(one, step, asked: chosen.Count > 0, Number("--from", 1) - 1);
    }

    static void Stop(PosixSignalContext context)
    {
        Session.Abort();
        Environment.Exit(130);
    }
});

static void Step(Series series, string step, bool asked, int from)
{
    var agents = series.Edit == "agents";
    switch (step)
    {
        case "subject":
            if (asked || !File.Exists(Path.Combine(series.Base, "project")))
                Subject.Prepare(series.Subject);
            break;
        case "measure":
            Quiet();
            if (from > 0)
                CheckCode(series);
            else
                RememberCode(series);
            Subject.Apply(series);
            Session.PrepareOffsets(series);
            if (agents)
            {
                Agents.Measure(series, from);
                break;
            }
            // Скорость машины плавает, поэтому группы чередуются. Последний круг с простоем нужен только для остатка памяти:
            // простой меняет следующий сценарий.
            for (var run = 0; run <= series.Runs; run++)
            {
                foreach (var group in series.Groups)
                {
                    Console.WriteLine($"{series.Name} {group} {(run == series.Runs ? "простой" : $"{run + 1}")}");
                    Session.Run(series, group, series.Folder(group, run == series.Runs ? "idle" : $"run{run}"), rest: run == series.Runs);
                }
            }
            break;
        case "snapshot":
            Quiet();
            CheckCode(series);
            Subject.Apply(series);
            if (agents)
                Agents.TakeShots(series, Moments);
            foreach (var group in series.Groups)
                TakeShots(series, group);
            break;
        case "live":
            if (!series.Groups.Contains("stock"))
                break;
            if (!Directory.Exists(Path.Combine(Toolchain.Work, "roslyn/trace-stock")))
                Toolchain.BuildVariant("trace-stock", "trace.patch");
            Directory.CreateDirectory(Path.GetDirectoryName(series.LiveLog)!);
            Shell.Run("dotnet", [Toolchain.Tool, "compile", "--roslyn", Path.Combine(Toolchain.Work, "roslyn/trace-stock"), "--live", series.LiveLog, Path.Combine(series.Base, "case")]);
            break;
        case "join":
            CheckCode(series);
            string Text(Edit edit) => $"{edit.File}: {edit.After.Replace(edit.Before, "").Trim()}";
            // Дополненный ряд сохраняет заходы, которыми получены остальные сценарии.
            var append = !agents && series.Groups.Length < Study.Scenarios.Count && File.Exists(Provenance.PathOf(series.Table(".tsv")));
            var files = agents ? Agents.Write(series) : Join.Write(series);
            var edit = agents ? string.Join("; ", Study.AgentEdits.Where(e => e.Key.Subject == series.Subject).Select(e => $"agent {e.Key.Agent}: {Text(e.Value)}").Prepend($"second worktree: {Text(Study.Edits[(series.Subject, "body")])}"))
                : Text(Study.Edits[(series.Subject, series.Edit)]);
            var groups = agents ? "" : $" --groups {string.Join(',', series.Groups)}";
            Console.WriteLine(Provenance.Write(files, $"mise run profile:areas -- --subject {series.Subject} --edit {series.Edit}{groups} --runs {series.Runs} --shots {series.Shots}",
                [(series.Subject, Subject.Source(series.Subject))],
                [("sdk", Toolchain.Sdk), ("runs", $"{series.Runs}"), ("files", $"{Subject.Files(series)}"), ("edit", edit)], Study.Code, append));
            break;
    }
}

static void TakeShots(Series series, string group)
{
    var plan = Study.Scenarios[group].ToDictionary(name => name, name => name.EndsWith('~') ? [] : Moments(series.Measured(group, name).Median, series.Shots));
    Console.WriteLine($"{series.Name} {group}: снимков {string.Join(", ", plan.Values.Select(m => m.Length))}");
    Session.Run(series, group, series.Folder(group, "shots"), plan);
}

/// <summary>Моменты снимков: начало каждой фазы, середины фаз (в долгих не меньше трёх), остальные поровну по времени, и конец.</summary>
static double[] Moments(Scenario result, int count)
{
    var (phases, end) = result.Boundaries();
    // Короткий сценарий от прогона к прогону меняется сильнее, и часть моментов может не наступить.
    if (end < 5)
        count *= 2;
    double[] edges = [.. phases.Select(p => p.At), end];
    var chosen = new List<double> { end * 0.995 };
    foreach (var (start, stop) in edges.Zip(edges.Skip(1)))
    {
        var length = stop - start;
        if (length <= 0.03)
        {
            chosen.Add(start + length / 2);
            continue;
        }
        var inside = Math.Max(length > 0.3 ? 3 : 1, (int)Math.Round(count * length / end));
        chosen.AddRange(start == 0 && inside == 1 ? [length / 2] : Enumerable.Range(start == 0 ? 1 : 0, start == 0 ? inside - 1 : inside).Select(i => start + length * i / inside));
    }
    return [.. chosen.Order()];
}

/// <summary>Чужой сервер компиляции или узел MSBuild занял бы память и ядра, поэтому при них замер не начинается.</summary>
static void Quiet()
{
    var busy = Proc.All().Where(pid => pid != Environment.ProcessId && Proc.Command(pid) is var command && command.Any(a => a.EndsWith("VBCSCompiler.dll") || a.EndsWith("/VBCSCompiler") || a.Contains("/nodemode:"))).ToArray();
    if (busy.Length > 0)
        throw new Refusal($"работают серверы сборки ({string.Join(", ", busy)}): dotnet build-server shutdown");
}

static string CodeFile(Series series) => Path.Combine(series.Base, "runs", series.Edit, "code");

static string CodeNow() => string.Concat(Study.Code.Select(path => $"{path} {Shell.Output("git", ["-C", Toolchain.Repo, "rev-parse", $"HEAD:{path}"])}"));

/// <summary>Паспорт пишется в конце, а код запоминается в начале: незакоммиченный код отвергается до многочасового замера.</summary>
static void RememberCode(Series series)
{
    if (Shell.Output("git", ["-C", Toolchain.Repo, "status", "--porcelain", "--", .. Study.Code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Directory.CreateDirectory(Path.GetDirectoryName(CodeFile(series))!);
    File.WriteAllText(CodeFile(series), CodeNow());
}

static void CheckCode(Series series)
{
    if (!File.Exists(CodeFile(series)) || File.ReadAllText(CodeFile(series)) != CodeNow())
        throw new Refusal("код изменился после прогонов, нужен новый замер: шаг measure");
}
