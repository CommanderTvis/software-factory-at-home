#!/usr/bin/env dotnet
// На скольких настоящих проектах с тестами sfah test повторяет сборку без MSBuild, а какие отдаёт dotnet build и почему.
//   mise run profile:tests:survey                     все репозитории
//   mise run profile:tests:survey -- --only quartznet пробный прогон одного, без записи таблицы
// Каждый проект запускается дважды подряд с фильтром, под который не подходит ни один тест: первая сборка записывается, вторая обязана
// обойтись записью. Времени здесь не меряют, его меряет profiling/tests.cs. Нужны около 15 ГБ диска и полчаса.
#:property PublishAot=false
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include lib/Shell.cs
#:include lib/Table.cs
#:include lib/Toolchain.cs
using System.Text.RegularExpressions;

// Репозитории выбраны до первого запуска: разные средства тестов, разные настройки сборки, полные решения.
(string Name, string Url, string Commit)[] repositories =
[
    ("nopcommerce", "https://github.com/nopSolutions/nopCommerce", "3df67943621acec9ce23a6067a0e720c698cc566"),
    ("jellyfin", "https://github.com/jellyfin/jellyfin", "ffe846719ecd80449edb51ad0aaf67dbea139534"),
    ("quartznet", "https://github.com/quartznet/quartznet", "3a58b56a356f25bbe0ad95a669b2fbf4ed99f3a0"),
    ("spectre.console", "https://github.com/spectreconsole/spectre.console", "794621b350f3e97c6c4291c56a33d286a869f91e"),
    ("osu", "https://github.com/ppy/osu", "fbbb469a0f91864804a1bd2b1f39a03b020a8add"),
    ("wasabi", "https://github.com/WalletWasabi/WalletWasabi", "b7840895ef1e001dacbba9f8adf5b21cbf12b7b7"),
];

return Provenance.Run(() =>
{
    var only = args is ["--only", var name] ? name : args.Length == 0 ? "" : throw new Refusal("параметр один: --only имя");
    var sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");
    const string Home = "/var/tmp/sfah-survey";
    (string, string)[] settings = [("SFAH_HOME", Home), ("DOTNET_CLI_TELEMETRY_OPTOUT", "1")];
    var rows = new List<object[]>();
    foreach (var (repository, url, commit) in repositories.Where(one => only.Length == 0 || one.Name == only))
    {
        var tree = Path.Combine(Toolchain.Work, "survey", repository);
        Toolchain.Checkout(tree, url, commit);
        Shell.Run("git", ["-C", tree, "checkout", "-q", "--", "."]);
        Shell.Run("git", ["-C", tree, "clean", "-xdffq"]);
        Shell.Delete(Home);
        string[] projects = [.. Shell.Output("git", ["-C", tree, "ls-files", "*.csproj"]).Split('\n').Where(path => Path.GetFileName(path).Contains("Test", StringComparison.Ordinal))];
        foreach (var project in projects)
        {
            var first = Ask(project);
            // Не проект с тестами, а помощник рядом с ним.
            if (first.Contains("has no tests to run", StringComparison.Ordinal))
                continue;
            var again = first.Contains("error ", StringComparison.Ordinal) && !first.Contains("no tests ran", StringComparison.Ordinal) ? "" : Ask(project);
            var reason = Regex.Match(first, "the next run needs dotnet build too: (.*)") is { Success: true } refused ? refused.Groups[1].Value : "";
            var result = again.Length == 0 ? "not built" : again.Contains("building with dotnet build", StringComparison.Ordinal) ? "msbuild" : "direct";
            if (again.Length == 0)
                reason = first.Split('\n').First(line => line.Contains("error ", StringComparison.Ordinal));
            else if (result == "direct")
                reason = Regex.Match(again, "running dotnet test --no-build: (.*)") is { Success: true } partly ? "tests: " + partly.Groups[1].Value : "";
            rows.Add([repository, project, result, reason.Replace(tree + "/", "", StringComparison.Ordinal).Trim()]);
            Console.WriteLine(string.Join("  ", rows[^1]));
        }
        Shell.Capture(sfah, ["stop"], env: settings);

        string Ask(string project)
        {
            while (true)
            {
                var (code, output, errors) = Shell.Capture(sfah, ["test", project, "--filter", "FullyQualifiedName~SfahNoSuchTest", "--deadline", "240"], tree, settings);
                if (code != 4)
                    return output + errors;
            }
        }
    }
    foreach (var group in rows.GroupBy(row => row[2]))
        Console.WriteLine($"{group.Key}: {group.Count()}");
    if (only.Length > 0)
        return;
    var file = Path.Combine(Toolchain.Repo, "profiling/results/tests/survey.tsv");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    Table.Write(file, ["repository", "project", "second_run", "reason"], rows);
    Console.WriteLine(Provenance.Write([file], "mise run profile:tests:survey", repositories.Select(one => (one.Name, $"{one.Url}@{one.Commit}")), [], [.. Provenance.Code, "profiling/tests-survey.cs"]));
});
