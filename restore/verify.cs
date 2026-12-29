#!/usr/bin/env dotnet
// Сверка движка со штатным dotnet restore: все файлы, которые пишет restore, и распакованные пакеты, байт в байт.
//
//   mise run restore:verify                          все проекты, около часа; таблица restore/results/corpus.tsv с паспортом
//   mise run restore:verify -- --subject Dapper      один проект, таблица не пишется
//
// Для каждого проекта: штатный restore с пустой папкой пакетов, движок с пустой папкой пакетов, потом новый worktree —
// движок по сохранённому графу и штатный в той же папке.
//
// Три вещи меняются и у самого штатного restore от запуска к запуску, они считаются отдельно (varies):
//   project.nuget.cache перечисляет пакет, одноимённый с проектом решения, только если другой проект успел его поставить;
//   решение с RestoreUseStaticGraphEvaluation каждый раз получает немного другой граф, поэтому движок сверяется ещё и по графу того самого запуска;
//   пакет, который есть в нескольких источниках, берётся у того, кто ответил первым, а подпись источника у каждого своя.
#:property PublishAot=false
#:include lib/Lab.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run restore:verify -- [--subject имя]... [--parallel 2] [--sfah программа] [--direct]", ["--subject", "--parallel", "--sfah"], ["--direct"]);
    var program = Path.GetFullPath(options["--sfah"] ?? Host.At("target/release/sfah"));
    if (!File.Exists(program))
        throw new Refusal($"нет {program}: cargo build --release");
    var subjects = Subject.Chosen(options);
    using var mirror = options.Has("--direct") ? null : new Mirror();
    var rows = new string[subjects.Length];
    Parallel.For(0, subjects.Length, new ParallelOptions { MaxDegreeOfParallelism = int.Parse(options["--parallel"] ?? "2", CultureInfo.InvariantCulture) }, at =>
    {
        try
        {
            rows[at] = new Check(subjects[at], mirror, program).Run();
        }
        catch (Exception error) when (error is Refusal or IOException)
        {
            rows[at] = $"{subjects[at].Name}\t{error.Message.ReplaceLineEndings(" ")}";
        }
        Console.WriteLine(rows[at]);
    });
    if (options.All("--subject").Length > 0 || options.Has("--direct"))
        return;
    var file = Host.At("restore/results/corpus.tsv");
    File.WriteAllLines(file, [Check.Header, .. rows]);
    Provenance.Write([file], "mise run restore:verify", subjects.Select(s => (s.Name, $"{s.Url} {s.Commit}")), [("network", "restore/mirror.cs, no limit")], Lab.Code);
});

internal sealed class Check(Subject subject, Mirror? mirror, string program)
{
    public const string Header = "subject\tstock\tengine\treason\tprojects\tfiles\tfiles_different\tpackages\tvaries\tpackage_files\tpackage_files_different\tpackages_only_stock\tbytes_only_stock\tworktree\tworktree_different\tworktree_graph";

    private readonly List<string> notes = [];

    public string Run()
    {
        subject.Prepare();
        using var box = new Box(subject.Name, mirror);
        box.Clear();
        var folder = subject.Folder;
        Lab.Forget(folder);
        var stock = box.Stock(folder, subject.Solution);
        var files = Lab.Outputs(folder);
        if (stock.Code != 0 && files.Count == 0)
        {
            var refused = box.Engine(program, folder, subject.Solution);
            return Row(stock.Code, refused.Code == 2 ? "stock fails" : "different", Reason(refused.Text), 0, 0, 0, 0, 0, 0, 0, 0, 0, "", 0, "");
        }
        var caches = Lab.Caches(folder, files.Keys);
        var plan = Path.Combine(box.Root, "graph.json");
        var isStatic = Lab.Graph(folder, subject.Solution, plan);
        var packages = Lab.Packages(box.Packages);
        var contents = Lab.Contents(box.Packages);
        var sizes = packages.Keys.Where(f => f.EndsWith(".nupkg", StringComparison.Ordinal)).ToDictionary(f => f, f => new FileInfo(Path.Combine(box.Packages, f)).Length);
        var projects = files.Keys.Count(f => f.EndsWith("project.assets.json", StringComparison.Ordinal));
        box.Clear(box.Packages, box.Http);
        Lab.Forget(folder);

        var engine = box.Engine(program, folder, subject.Solution);
        if (engine.Code == 2)
            return Row(stock.Code, "handed over", Reason(engine.Text), projects, files.Count, 0, sizes.Count, 0, 0, 0, 0, 0, "", 0, "");
        var written = Difference.Of(files, Lab.Outputs(folder));
        written = written.Without(Lab.Caches(folder, written.Different), caches, out var varies);
        if (isStatic)
            written = Replayed(box, plan, folder, written, files, caches, ref varies);
        Note("файлы", written.Different, written.OnlyFirst, written.OnlySecond);
        var unpacked = Difference.Of(packages, Lab.Packages(box.Packages));
        var others = Lab.Contents(box.Packages);
        bool IsOtherSource(string file)
        {
            var package = string.Join('/', file.Split('/')[..2]);
            var name = Path.GetFileName(file);
            return (name == ".nupkg.metadata" || name == ".signature.p7s" || name.EndsWith(".nupkg", StringComparison.Ordinal) || name.EndsWith(".nupkg.sha512", StringComparison.Ordinal))
                && contents.TryGetValue(package, out var own) && others.TryGetValue(package, out var other) && own == other;
        }
        var signed = unpacked.Different.Concat(unpacked.OnlyFirst).Concat(unpacked.OnlySecond).Where(IsOtherSource).ToArray();
        varies += signed.Select(file => string.Join('/', file.Split('/')[..2])).Distinct().Count();
        unpacked = unpacked with { Different = [.. unpacked.Different.Except(signed)], OnlyFirst = [.. unpacked.OnlyFirst.Except(signed)], OnlySecond = [.. unpacked.OnlySecond.Except(signed)] };
        // Пакеты, которые штатный restore скачал, но ни один проект не использует: движок их не качает.
        var installed = unpacked.OnlyFirst.Where(sizes.ContainsKey).ToArray();
        var skipped = installed.Select(f => Path.GetDirectoryName(f)! + "/").ToHashSet();
        var missing = unpacked.OnlyFirst.Where(f => !skipped.Any(s => f.StartsWith(s, StringComparison.Ordinal))).ToArray();
        Note("пакеты", unpacked.Different, missing, unpacked.OnlySecond);

        // Новый worktree: движок берёт граф, сохранённый в первом, штатный считает заново.
        var copy = Path.Combine(box.Root, "worktree");
        Host.Copy(folder, copy, "obj", "bin", ".git");
        File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: elsewhere\n");
        mirror?.Requests();
        var second = box.Engine(program, copy, subject.Solution);
        var fresh = Lab.Outputs(copy);
        var freshCaches = Lab.Caches(copy, fresh.Keys);
        Lab.Forget(copy);
        var again = box.Stock(copy, subject.Solution);
        var stockAgain = Lab.Outputs(copy);
        var moved = Difference.Of(stockAgain, fresh);
        moved = moved.Without(Lab.Caches(copy, moved.Different), freshCaches, out var alsoVaries);
        varies += alsoVaries;
        if (Lab.Graph(copy, subject.Solution, plan))
            moved = Replayed(box, plan, copy, moved, stockAgain, Lab.Caches(copy, stockAgain.Keys), ref varies);
        Note("worktree", moved.Different, moved.OnlyFirst, moved.OnlySecond);
        var graph = second.Text.Split('\n').FirstOrDefault(l => l.StartsWith("graph: ", StringComparison.Ordinal))?.Split(';')[0]["graph: ".Length..] ?? Reason(second.Text);
        var isEqual = written.IsEqual && unpacked.Different.Length + missing.Length + unpacked.OnlySecond.Length == 0 && moved.IsEqual
            && engine.Code == stock.Code && second.Code == again.Code;
        return Row(stock.Code, isEqual ? "equal" : "different", isEqual ? "" : string.Join("; ", notes), projects, files.Count, Count(written),
            sizes.Count - installed.Length, varies, unpacked.Same, unpacked.Different.Length + missing.Length + unpacked.OnlySecond.Length, installed.Length, installed.Sum(f => sizes[f]),
            moved.IsEqual ? "equal" : "different", Count(moved), graph);
    }

    /// <summary>Сверяет движок со штатным по одному и тому же графу. Из первой сверки остаётся набор файлов: какие проекты восстанавливать.</summary>
    private Difference Replayed(Box box, string plan, string folder, Difference first, Dictionary<string, string> stock, Dictionary<string, string> caches, ref int varies)
    {
        var own = box.Replay(program, plan, folder);
        var again = Difference.Of(stock, Lab.Outputs(own));
        again = again.Without(Lab.Caches(own, again.Different), caches, out var few);
        varies += few + first.Different.Except(again.Different).Count();
        return again with { OnlyFirst = [.. again.OnlyFirst.Union(first.OnlyFirst)], OnlySecond = [.. again.OnlySecond.Union(first.OnlySecond)] };
    }

    private static int Count(Difference it) => it.Different.Length + it.OnlyFirst.Length + it.OnlySecond.Length;

    private void Note(string what, params string[][] lists)
    {
        foreach (var (name, list) in new[] { "другие", "нет", "лишние" }.Zip(lists).Where(p => p.Second.Length > 0))
            notes.Add($"{what}, {name}: {string.Join(", ", list.Take(3))}");
    }

    private static string Reason(string text) => text.Split('\n').FirstOrDefault(l => l.StartsWith("sfah: ", StringComparison.Ordinal))?["sfah: ".Length..].Trim() ?? text.Trim().ReplaceLineEndings(" ");

    private string Row(params object[] values) => string.Join('\t', [subject.Name, .. values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)!.Replace(Lab.Root, "").Replace('\t', ' '))]);
}
