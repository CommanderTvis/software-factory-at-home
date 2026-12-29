#!/usr/bin/env dotnet
// Предупреждения об обрезке и AOT те же, что у выпускной сборки. Раздельная сборка их не даёт: она не видит программу целиком.
//   mise run ilc:warnings -- <папка или .csproj> [параметры dotnet build]
//   mise run ilc:warnings -- --check [--save]    сверить с выпускной сборкой на программах из ilc/subjects, --save пишет ilc/results/objects-warnings.tsv
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include objects/Separate.cs

using System.Diagnostics;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    if (args.Length == 0)
        throw new Refusal("mise run ilc:warnings -- <папка или .csproj> [параметры dotnet build] | --check [--save]");
    Ilc.Build();
    if (args[0] != "--check")
    {
        using var build = Process.Start("dotnet", Arguments(Path.GetFullPath(args[0]), args[1..]));
        build.WaitForExit();
        if (build.ExitCode != 0)
            throw new Refusal("не собралось");
        return;
    }

    List<string> rows = ["subject\trelease\tscan\tmissing\textra\trelease_s\tscan_s"];
    foreach (var subject in new[] { new Subject("probe", "probe", null, null, ".", "probe", "", "", "") }.Concat(Subject.All))
    {
        var project = Separate.Copy(subject, "warnings");
        var file = Path.Combine(project, subject.Assembly + ".csproj");
        // Код программы probe не компонуется, но предупреждения к этому времени уже напечатаны.
        var release = Probe.Run("dotnet", Ilc.Publish(project, subject, "-clp:PerformanceSummary", "-p:TrimmerSingleWarn=false"), project, Ilc.Quiet, 1800);
        Host.Delete(Path.Combine(project, "bin"));
        Host.Delete(Path.Combine(project, "obj/Release"));
        var scan = Probe.Run("dotnet", Arguments(file, ["-clp:PerformanceSummary", "-p:TrimmerSingleWarn=false"]), project, Ilc.Quiet, 1800).Require();
        HashSet<string> expected = Warnings(release.Text), actual = Warnings(scan);
        rows.Add(string.Join('\t', subject.Name, expected.Count, actual.Count, expected.Except(actual).Count(), actual.Except(expected).Count(), Seconds(release.Text), Seconds(scan)));
        Console.WriteLine(rows[^1]);
        foreach (var warning in expected.Except(actual).Select(text => "- " + text).Concat(actual.Except(expected).Select(text => "+ " + text)))
            Console.WriteLine($"    {warning}");
    }
    if (args.Contains("--save"))
    {
        var data = Host.At("ilc/results/objects-warnings.tsv");
        File.WriteAllLines(data, rows);
        Provenance.Write([data], "mise run ilc:warnings -- --check --save", Subject.All.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")), [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/warnings.cs"]);
    }
});

// Публикация без компоновки: сначала перечень её файлов, потом ILC. Папки свои, иначе сборки по очереди с раздельной переделывали бы и код .NET.
static string[] Arguments(string project, string[] more) =>
[
    "build", project, "-t:Build;ComputeResolvedFilesToPublishList;IlcCompile", "-p:_IsPublishing=true", "-c", "Release", "-r", "linux-x64", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-v", "m",
    $"-p:CustomAfterDirectoryBuildProps={Host.At("ilc/objects/Separate.props")}", "-p:IlcWarningsOnly=true", "-p:IntermediateOutputPath=obj/warnings/", "-p:OutputPath=bin/warnings/", .. more,
];

static string Seconds(string text) => Regex.Match(text, @"(\d+) ms\s+IlcCompile\s") is { Success: true } match ? Ilc.Number(double.Parse(match.Groups[1].Value) / 1000) : "";

// Только предупреждения ILC. В начале путь к файлу или сборке, в конце проект в скобках: он один и тот же.
static HashSet<string> Warnings(string text) =>
    [.. Regex.Matches(text, @"^\s*(\S.*?analysis (?:warning|error) IL\d+: .*?|\S.*? : warning IL\d+: .*?)(?: \[[^\]]*\])?\s*$", RegexOptions.Multiline).Select(match => match.Groups[1].Value)];
