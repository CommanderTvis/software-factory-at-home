#!/usr/bin/env dotnet
// Сколько настоящих проектов задевает каждый отказ воркера Kotlin. Берёт самые популярные репозитории Kotlin на GitHub
// и читает список их файлов и файлы сборки, сами проекты не собираются. Поэтому это оценка: отказ, который видно только в Gradle, сюда не попадёт.
//
//   mise run kotlin:coverage                  повторить по закреплённым коммитам из kotlin/results/coverage.tsv
//   mise run kotlin:coverage -- --renew 100   взять с GitHub новый список
#:property PublishAot=false
#:include lib/Subjects.cs
#:include ../scripts/lib/Options.cs
#:include ../scripts/lib/Probe.cs

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:coverage -- [--renew сколько]", ["--renew"]);
    var file = Host.At("kotlin/results/coverage.tsv");
    var projects = options["--renew"] is { } count
        ? Popular(int.Parse(count, CultureInfo.InvariantCulture))
        : [.. File.ReadAllLines(file).Skip(1).Select(l => l.Split('\t')).Select(c => (c[0], c[1]))];
    var rows = new string[projects.Count];
    Parallel.For(0, projects.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => rows[i] = Survey.Read(projects[i].Name, projects[i].Commit));
    File.WriteAllLines(file, [$"project\tcommit\tbuild\t{string.Join('\t', Survey.Causes)}", .. rows]);
    Console.WriteLine(Provenance.Write([file], "mise run kotlin:coverage", [], [], ["kotlin/coverage.cs"]));

    var known = rows.Select(r => r.Split('\t')).ToArray();
    var gradle = known.Where(r => r[2] == "gradle").ToArray();
    Console.WriteLine($"репозиториев {known.Length}, из них с Gradle и Kotlin {gradle.Length}, без причин для отказа {gradle.Count(r => r.Skip(3).All(c => c == "0"))}");
    for (var cause = 0; cause < Survey.Causes.Length; cause++)
        Console.WriteLine($"{Survey.Causes[cause],-14} задевает {gradle.Count(r => r[cause + 3] != "0"),3}, единственная причина {gradle.Count(r => r[cause + 3] != "0" && r.Skip(3).Count(c => c != "0") == 1),3}");
});

static List<(string Name, string Commit)> Popular(int count)
{
    using var client = new HttpClient();
    client.DefaultRequestHeaders.UserAgent.ParseAdd("coverage-survey");
    var found = new List<(string, string)>();
    for (var page = 1; found.Count < count; page++)
    {
        var answer = client.GetStringAsync($"https://api.github.com/search/repositories?q=language:kotlin+archived:false&sort=stars&order=desc&per_page=100&page={page}").GetAwaiter().GetResult();
        found.AddRange(JsonNode.Parse(answer)!["items"]!.AsArray().Take(count - found.Count).Select(item => (string)item!["full_name"]!)
            .AsParallel().AsOrdered().WithDegreeOfParallelism(4)
            .Select(name => (name, Host.Output("git", "ls-remote", $"https://github.com/{name}", "HEAD").Split('\t')[0])));
    }
    return found;
}

internal static class Survey
{
    public static readonly string[] Causes = ["android", "multiplatform", "ksp", "kapt", "java"];

    /// <summary>Строка таблицы. В столбце причины — сколько файлов сборки или модулей её показывают.</summary>
    public static string Read(string name, string commit)
    {
        var folder = Path.Combine(Subject.Work, "coverage", name.Replace('/', '_'));
        if (!Directory.Exists(Path.Combine(folder, ".git")))
        {
            Git("init", "-q", folder);
            Git("-C", folder, "remote", "add", "origin", $"https://github.com/{name}");
        }
        // Без содержимого файлов: его git докачает только для файлов сборки.
        Git("-C", folder, "fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", commit);
        var files = Git("-C", folder, "ls-tree", "-r", "-z", "--name-only", commit).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        string[] build = [.. files.Where(f => Regex.IsMatch(f, @"(\.gradle|\.gradle\.kts|\.versions\.toml)$") && !Regex.IsMatch(f, "(^|/)(testData|test-data|fixtures|templates?)/"))];
        var isGradle = files.Any(f => Path.GetFileName(f) is "settings.gradle" or "settings.gradle.kts") && files.Any(f => f.EndsWith(".kt", StringComparison.Ordinal));
        // Плагины, объявленные в buildSrc и build-logic обычными классами Kotlin, тоже файлы сборки.
        string[] logic = [.. files.Where(f => Regex.IsMatch(f, @"(^|/)(buildSrc|build-logic)/.*\.kt$"))];
        string[] texts = isGradle && build.Length > 0 ? Contents(folder, commit, [.. build, .. logic]) : [];
        int Mentions(string pattern) => texts.Count(t => Regex.IsMatch(t, pattern));
        int[] causes =
        [
            Mentions(@"com\.android\.(application|library|kotlin\.multiplatform\.library|tools\.build)"),
            Mentions(@"kotlin\(""multiplatform""\)|org\.jetbrains\.kotlin\.multiplatform|kotlin-multiplatform"),
            Mentions(@"com\.google\.devtools\.ksp"),
            Mentions(@"kotlin\(""kapt""\)|kotlin-kapt|org\.jetbrains\.kotlin\.kapt"),
            isGradle ? Mixed(files) : 0,
        ];
        return string.Join('\t', name, commit, isGradle ? "gradle" : "other", string.Join('\t', causes));
    }

    /// <summary>Модули, где в основных исходниках есть и .kt, и .java.</summary>
    private static int Mixed(string[] files)
    {
        HashSet<string> Modules(string extension) => [.. files.Where(f => f.EndsWith(extension, StringComparison.Ordinal))
            .Select(f => Regex.Match(f, "^(.*?)(^|/)src/main/")).Where(m => m.Success).Select(m => m.Groups[1].Value)];
        return Modules(".kt").Intersect(Modules(".java")).Count();
    }

    /// <summary>checkout докачивает содержимое всех названных файлов за один запрос.</summary>
    private static string[] Contents(string folder, string commit, string[] files)
    {
        foreach (var chunk in files.Chunk(500))
            Git(["-C", folder, "checkout", "-q", commit, "--", .. chunk.Select(f => $":(literal){f}")]);
        return [.. files.Select(f => new FileInfo(Path.Combine(folder, f))).Where(f => f is { Exists: true, LinkTarget: null }).Select(f => File.ReadAllText(f.FullName))];
    }

    private static string Git(params string[] arguments) => Probe.Run("git", arguments, seconds: 300).Require();
}
