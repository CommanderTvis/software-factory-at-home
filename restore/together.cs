#!/usr/bin/env dotnet
// Много worktree сразу и убитое восстановление.
//
//   mise run restore:together                                      таблица restore/results/together.tsv с паспортом
//   mise run restore:together -- --worktrees 4 --kills 5 --sfah …  проба, таблица не пишется
//
// Первая часть: одинаковые worktree начинают одновременно с пустой папкой пакетов. Граф вычисляется один раз, каждый пакет скачивается один раз,
// файлы у всех такие же, как у одного движка в одиночку.
// Вторая: движок убивают (SIGKILL) в случайный миг. Каждый пакет, который после этого виден NuGet, распакован целиком; следующий запуск доводит дело до конца
// и убирает за убитым.
#:property PublishAot=false
#:include lib/Lab.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run restore:together -- [--subject OrchardCore] [--worktrees 8] [--kills 20] [--sfah программа]", ["--subject", "--worktrees", "--kills", "--sfah"]);
    int Number(string name, int usual) => int.Parse(options[name] ?? $"{usual}", CultureInfo.InvariantCulture);
    var program = Path.GetFullPath(options["--sfah"] ?? Host.At("target/release/sfah"));
    var name = options["--subject"] ?? "OrchardCore";
    var subject = Subject.All().FirstOrDefault(s => s.Name == name) ?? throw new Refusal($"нет проекта {name}");
    var (count, kills) = (Number("--worktrees", 8), Number("--kills", 20));
    subject.Prepare();
    using var mirror = new Mirror();
    using var box = new Box("together", mirror);
    box.Clear();
    mirror.Set(0, 0);
    var folders = Enumerable.Range(0, count).Select(i => Path.Combine(box.Root, $"worktree-{i}")).ToArray();
    foreach (var folder in folders)
    {
        Host.Copy(subject.Folder, folder, "obj", "bin", ".git");
        File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: elsewhere\n");
    }
    var rows = new List<string> { "check\tnumber\tresult" };
    void Say(string check, object number, bool isRight)
    {
        rows.Add(string.Create(CultureInfo.InvariantCulture, $"{check}\t{number}\t{(isRight ? "ok" : "wrong")}"));
        Console.WriteLine(rows[^1]);
    }

    var alone = Good(box.Engine(program, folders[0], subject.Solution));
    var packages = Lab.Packages(box.Packages);
    var files = Lab.Outputs(folders[0]);
    Say("projects restored alone", files.Keys.Count(f => f.EndsWith("project.assets.json", StringComparison.Ordinal)), alone.Text.Contains("graph: evaluated", StringComparison.Ordinal));
    var archives = packages.Keys.Count(f => f.EndsWith(".nupkg", StringComparison.Ordinal));

    box.Clear(box.Packages, box.Home);
    Lab.Forget(folders[0]);
    mirror.Requests();
    var answers = new Answer[count];
    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = count }, i => answers[i] = Good(box.Engine(program, folders[i], subject.Solution)));
    // Источник может ответить перенаправлением: такой ответ пуст.
    var downloads = mirror.Requests().Where(r => r.Bytes > 0 && r.Path.Split('?')[0].EndsWith(".nupkg", StringComparison.Ordinal)).Select(r => r.Path.Split('/')[^1]).ToArray();
    Say("worktrees restored at once", count, true);
    Say("graphs evaluated by MSBuild", answers.Count(a => a.Text.Contains("graph: evaluated", StringComparison.Ordinal)), answers.Count(a => a.Text.Contains("graph: evaluated", StringComparison.Ordinal)) == 1);
    Say("packages needed", archives, true);
    Say("package downloads", downloads.Length, downloads.Length == archives && downloads.Distinct().Count() == archives);
    // Пути внутри файлов у каждого worktree свои, поэтому сравнивается число файлов и повторный запуск в одиночку на том же месте.
    var wrong = 0;
    foreach (var folder in folders)
    {
        var together = Lab.Outputs(folder);
        Lab.Forget(folder);
        Good(box.Engine(program, folder, subject.Solution, "--force"));
        wrong += Difference.Of(Lab.Outputs(folder), together) is { IsEqual: true } && together.Count == files.Count ? 0 : 1;
    }
    Say("worktrees with other files than alone", wrong, wrong == 0);
    Say("package files that differ", Changed(packages, Lab.Packages(box.Packages)), Changed(packages, Lab.Packages(box.Packages)) == 0);

    // Граф уже есть: убивается то, что делает сам движок.
    box.Clear(box.Packages);
    Lab.Forget(folders[0]);
    var whole = Good(box.Engine(program, folders[0], subject.Solution)).Seconds;
    var random = new Random(1);
    var (visible, partial, unfinished, leftovers) = (0, 0, 0, 0);
    var staged = 0;
    for (var kill = 0; kill < kills; kill++)
    {
        box.Clear(box.Packages);
        Lab.Forget(folders[0]);
        var start = new ProcessStartInfo(program, ["restore", subject.Solution, "--strict"]) { WorkingDirectory = folders[0], RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var (variable, value) in box.Environment())
            start.Environment[variable] = value;
        using (var process = Process.Start(start)!)
        {
            process.StandardOutput.ReadToEndAsync();
            process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(whole * random.NextDouble())))
                process.Kill();
            process.WaitForExit();
        }
        if (Directory.Exists(box.Packages))
        {
            var left = Lab.Packages(box.Packages);
            staged += Directory.GetDirectories(box.Packages, ".sfah-*").Length;
            var ready = left.Keys.Where(f => f.EndsWith(".nupkg.metadata", StringComparison.Ordinal)).Select(f => Path.GetDirectoryName(f)! + "/").ToHashSet();
            visible += ready.Count;
            foreach (var package in ready.Where(p => !p.StartsWith(".sfah-", StringComparison.Ordinal)))
                partial += packages.Where(f => f.Key.StartsWith(package, StringComparison.Ordinal)).All(f => left.GetValueOrDefault(f.Key) == f.Value) ? 0 : 1;
        }
        Good(box.Engine(program, folders[0], subject.Solution));
        unfinished += Changed(packages, Lab.Packages(box.Packages)) == 0 && Difference.Of(files, Lab.Outputs(folders[0])).IsEqual ? 0 : 1;
        leftovers += Directory.GetDirectories(box.Packages, ".sfah-*").Length;
    }
    Say("killed restores", kills, true);
    Say("packages found after the kills", visible, visible > 0);
    Say("folders of unfinished packages after the kills", staged, true);
    Say("packages half unpacked", partial, partial == 0);
    Say("next restores with another result", unfinished, unfinished == 0);
    Say("folders left after the next restore", leftovers, leftovers == 0);
    if (rows.Any(r => r.EndsWith("wrong", StringComparison.Ordinal)))
        throw new Refusal("есть расхождения");
    if (args.Length > 0)
        return;
    var file = Host.At("restore/results/together.tsv");
    File.WriteAllLines(file, rows);
    Provenance.Write([file], "mise run restore:together", [(subject.Name, $"{subject.Url} {subject.Commit}")], [("network", "restore/mirror.cs, no limit"), ("seed", "1")], [.. Lab.Code, "restore/together.cs"]);
});

static Answer Good(Answer answer) => answer.Code == 0 ? answer : throw new Refusal($"код {answer.Code}: {answer.Text}");

// Время файлов, которых нет в архиве, у каждой распаковки своё; Lab.Packages его уже не учитывает.
static int Changed(Dictionary<string, string> first, Dictionary<string, string> second)
{
    var difference = Difference.Of(first, second);
    return difference.Different.Length + difference.OnlyFirst.Length + difference.OnlySecond.Length;
}
