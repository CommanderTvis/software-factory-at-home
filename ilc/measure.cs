#!/usr/bin/env dotnet
// Куда уходит время публикации с NativeAOT и сколько работы повторяется после правки. Нужны Linux x64, clang и lld, сеть при первом запуске.
//   mise run ilc:measure -- [--runs 5] [--subject имя] [phases variants repeat messages]
// Без названных шагов выполняет все. Программу из чужого репозитория публикует не больше трёх раз. Данные с паспортом: ilc/results, документ по ним строит ilc/report.cs.
#:include lib/Ilc.cs
#:include lib/Sampler.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:measure -- [--runs 5] [--subject имя] [phases variants repeat messages]", ["--runs", "--subject"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var subjects = options["--subject"] is { } name ? [Subject.Find(name)] : Subject.All;
    string[] steps = options.Rest.Count > 0 ? [.. options.Rest] : ["phases", "variants", "repeat", "messages"];
    Ilc.Build();
    foreach (var step in steps)
    {
        var (file, rows) = step switch
        {
            "phases" => ("phases.tsv", Phases(subjects, runs)),
            "variants" => ("variants.tsv", Variants(subjects, runs)),
            "repeat" => ("repeat.tsv", Repeat(subjects)),
            "messages" => ("messages.tsv", Messages()),
            _ => throw new Refusal($"нет шага {step}"),
        };
        var data = Host.At($"ilc/results/{file}");
        File.WriteAllLines(data, rows);
        Provenance.Write([data], $"mise run ilc:measure -- --runs {runs} {step}", subjects.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")),
            [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Ilc.Code, "ilc/measure.cs"]);
        Console.WriteLine(data);
    }
});

// Публикация целиком: с пустыми bin и obj, затем после правки одного тела метода.
static List<string> Phases(Subject[] subjects, int runs)
{
    List<string> rows = ["subject\tscenario\trun\t" + Run.Header];
    foreach (var subject in subjects)
    {
        var project = Fresh(subject);
        for (var run = 1; run <= Runs(subject, runs); run++)
        {
            Clean(project);
            subject.Edit(project, apply: false);
            rows.Add($"{subject.Name}\tclean\t{run}\t{Publish(subject, project)}");
            subject.Edit(project, apply: true);
            rows.Add($"{subject.Name}\tedit\t{run}\t{Publish(subject, project)}");
            subject.Edit(project, apply: false);
            Console.WriteLine(rows[^2] + "\n" + rows[^1]);
        }
    }
    return rows;
}

// Готовые настройки, которые могли бы ускорить сборку. Вариант multi собирает каждую сборку отдельно, фреймворк один раз.
static List<string> Variants(Subject[] subjects, int runs)
{
    string[] lld = ["-p:LinkerFlavor=lld"], plain = ["-p:NativeDebugSymbols=false"], slow = ["-p:Optimize=false"];
    (string Name, string[] Arguments)[] variants =
    [
        ("default", []), ("size", ["-p:OptimizationPreference=Size"]), ("speed", ["-p:OptimizationPreference=Speed"]), ("noopt", slow), ("nodebug", plain),
        ("lld", lld), ("nodebug-lld", [.. plain, .. lld]), ("noopt-nodebug-lld", [.. slow, .. plain, .. lld]), ("multi-lld", [.. Multi(), .. plain, .. lld]),
    ];
    List<string> rows = ["subject\tvariant\trun\t" + Run.Header];
    foreach (var subject in subjects)
    {
        var project = Fresh(subject);
        // Большой программе хватает крайних вариантов: каждая её публикация идёт больше минуты.
        var chosen = subject.Url is null ? variants : [.. variants.Where(v => v.Name is "default" or "nodebug-lld" or "noopt-nodebug-lld")];
        if (chosen.Any(v => v.Name == "multi-lld") && !Directory.Exists(Host.At("artifacts/ilc/framework")))
        {
            Clean(project);
            rows.Add($"{subject.Name}\tmulti-lld-first\t1\t{Publish(subject, project, variants[^1].Arguments)}");
        }
        for (var run = 1; run <= Runs(subject, runs); run++)
        {
            // Через раз в обратном порядке: иначе медленный сдвиг машины достался бы одним и тем же вариантам.
            foreach (var (name, arguments) in run % 2 == 0 ? chosen.Reverse() : chosen)
            {
                Clean(project);
                rows.Add($"{subject.Name}\t{name}\t{run}\t{Publish(subject, project, arguments)}");
                Console.WriteLine(rows[^1]);
            }
        }
    }
    return rows;
}

static int Runs(Subject subject, int runs) => subject.Url is null ? runs : Math.Min(runs, 3);

// NETCoreSdkVersion не доходит до проекта фреймворка, а пути по умолчанию увели бы его объектные файлы в папку пакета.
static string[] Multi()
{
    var directory = Host.At("artifacts/ilc/framework");
    return ["-p:IlcMultiModule=true", $"-p:NETCoreSdkVersion={Ilc.Sdk}", $"-p:FrameworkLibPath={directory}/lib", $"-p:FrameworkObjPath={directory}/obj"];
}

// Опись узлов объектного файла до и после правки: что вышло тем же самым.
static List<string> Repeat(Subject[] subjects)
{
    List<string> rows = ["subject\tkind\tcount\tsame\tbytes\tsame_bytes\tjit_ms\tsame_jit_ms"];
    foreach (var subject in subjects)
    {
        var project = Fresh(subject);
        Dictionary<(string, string), (long Size, string Hash, double Jit)>[] states = [.. new[] { false, true }.Select(edited =>
        {
            Clean(project);
            subject.Edit(project, edited);
            var file = Host.At($"artifacts/ilc/nodes-{subject.Name}.tsv");
            Probe.Run("dotnet", Ilc.Publish(project, subject, $"-p:IlcToolsPath={Ilc.Tools}/"), project, [.. Ilc.Quiet, ("ILC_NODES", file)], 1800).Require();
            var nodes = new Dictionary<(string, string), (long, string, double)>();
            foreach (var parts in File.ReadLines(file).Select(line => line.Split('\t')))
                nodes[(parts[0], parts[1])] = (long.Parse(parts[2], CultureInfo.InvariantCulture), parts[3], double.Parse(parts[4], CultureInfo.InvariantCulture));
            return nodes;
        })];
        subject.Edit(project, apply: false);
        foreach (var kind in new[] { "code", "data" })
        {
            var after = states[1].Where(n => (n.Key.Item1 == "MethodCodeNode") == (kind == "code")).ToArray();
            var same = after.Where(n => states[0].TryGetValue(n.Key, out var before) && before.Hash == n.Value.Hash).ToArray();
            rows.Add(string.Join('\t', subject.Name, kind, after.Length, same.Length, after.Sum(n => n.Value.Size), same.Sum(n => n.Value.Size),
                Ilc.Number(after.Sum(n => n.Value.Jit)), Ilc.Number(same.Sum(n => n.Value.Jit))));
            Console.WriteLine(rows[^1]);
        }
    }
    return rows;
}

// Какие сообщения даёт dotnet build с анализаторами, а какие только публикация. Программа probe не компонуется: в ней вызов библиотеки, которой нет.
static List<string> Messages()
{
    var subject = new Subject("probe", "probe", null, null, ".", "probe", "", "", "");
    var project = Fresh(subject);
    var build = Codes(Probe.Run("dotnet", ["build", .. Ilc.Publish(project, subject).Skip(1)], project, Ilc.Quiet).Require());
    Clean(project);
    var publish = Codes(Probe.Run("dotnet", Ilc.Publish(project, subject), project, Ilc.Quiet).Text);
    return ["code\tbuild\tpublish", .. build.Union(publish).Order(StringComparer.Ordinal).Select(code => $"{code}\t{(build.Contains(code) ? 1 : 0)}\t{(publish.Contains(code) ? 1 : 0)}")];
}

static HashSet<string> Codes(string text) =>
    [.. Regex.Matches(text, @"(?:warning|error) (IL\d+|CA\d+|CS\d+)").Select(m => m.Groups[1].Value), .. text.Contains("undefined reference", StringComparison.Ordinal) ? ["undefined reference"] : Array.Empty<string>()];

static string Fresh(Subject subject)
{
    var project = Ilc.Prepare(subject);
    Ilc.Restore(project, subject);
    return project;
}

static void Clean(string project)
{
    Host.Delete(Path.Combine(project, "bin"));
    Host.Delete(Path.Combine(project, "obj/Release"));
}

static Run Publish(Subject subject, string project, params string[] more)
{
    var phases = Host.At("artifacts/ilc/phases.tsv");
    File.Delete(phases);
    using var memory = new Sampler();
    var answer = Probe.Run("dotnet", Ilc.Publish(project, subject, [$"-p:IlcToolsPath={Ilc.Tools}/", "-clp:PerformanceSummary", .. more]), project,
        [.. Ilc.Quiet, ("ILC_PHASES", phases)], 1800);
    memory.Dispose();
    var time = File.Exists(phases) ? File.ReadLines(phases).Select(line => line.Split('\t')).ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture)) : [];
    double Phase(string name) => time.GetValueOrDefault(name);
    double Target(string name) => Regex.Match(answer.Text, $@"(\d+) ms\s+{name}\s") is { Success: true } match ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) / 1000 : 0;
    var binary = Path.Combine(project, "bin/Release/net11.0/linux-x64/publish", subject.Assembly);
    if (answer.Code != 0 && more.Length == 0)
        answer.Require();
    return new Run(answer.Code == 0, answer.Seconds, Target("CoreCompile"), Phase("process"), Phase("scan"), Phase("compile.mark") + Phase("compile.sort"), Phase("compile.methods"),
        Phase("compile.jit.threads"), Phase("write"), Target("LinkNative"), memory.Peak("csc"), memory.Peak("ilc"), memory.Peak("link"), memory.Total, answer.Code == 0 ? new FileInfo(binary).Length : 0);
}

/// <summary>Одна публикация, секунды и МБ. Jit — стена этапа, JitCpu — сумма по потокам. Link включает отделение отладочных данных.</summary>
internal sealed record Run(bool Ok, double Total, double Csc, double Ilc, double Scan, double Mark, double Jit, double JitCpu, double Write, double Link,
    long CscMb, long IlcMb, long LinkMb, long TotalMb, long Bytes)
{
    public const string Header = "ok\ttotal_s\tcsc_s\tilc_s\tscan_s\tmark_s\tjit_s\tjit_cpu_s\twrite_s\tlink_s\tcsc_mb\tilc_mb\tlink_mb\ttotal_mb\tbytes";

    public override string ToString() => string.Join('\t', [Ok ? "1" : "0", .. new[] { Total, Csc, Ilc, Scan, Mark, Jit, JitCpu, Write, Link }.Select(global::Ilc.Number),
        CscMb.ToString(), IlcMb.ToString(), LinkMb.ToString(), TotalMb.ToString(), Bytes.ToString()]);
}
