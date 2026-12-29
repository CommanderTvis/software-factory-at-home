#!/usr/bin/env dotnet
// Замеряет раздельную сборку ILC: время, память и место на диске для каждой программы и вида правки, рядом с выпускной сборкой.
//   mise run ilc:objects-measure -- [--runs 3] [--subject имя] [edits|links ...]
// edits: выпускная сборка, первая на пустом кеше, каждая правка из objects/DailyEdits.cs и вторая рабочая копия. links: чем компоновать.
// Данные с паспортом: ilc/results/objects-times.tsv и objects-links.tsv.
#:include lib/Ilc.cs
#:include lib/Sampler.cs
#:include warm/Edits.cs
#:include objects/Separate.cs
#:include objects/DailyEdits.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:objects-measure -- [--runs 3] [--subject имя] [edits|links ...]", ["--runs", "--subject"]);
    var runs = int.Parse(options["--runs"] ?? "3", CultureInfo.InvariantCulture);
    var subjects = options["--subject"] is { } name ? [Subject.Find(name)] : Subject.All;
    Ilc.Build();
    foreach (var (step, file, measure) in new (string, string, Func<Subject, int, List<string>>)[] { ("edits", "objects-times", Edits), ("links", "objects-links", Links) })
    {
        if (options.Rest.Count > 0 && !options.Rest.Contains(step))
            continue;
        List<string> rows = [step == "edits" ? "subject\trun\tkind\tilc_s\tlink_s\ttotal_s\ttotal_mb\tcompiled\tcache_mb\tprogram_mb\tfallback" : "subject\trun\tvariant\tlink_s\ttotal_mb\tprogram_mb"];
        foreach (var subject in subjects)
        {
            for (var run = 1; run <= runs; run++)
            {
                foreach (var row in measure(subject, run))
                    rows.Add(row);
            }
        }
        var data = Host.At($"ilc/results/{file}.tsv");
        File.WriteAllLines(data, rows);
        Provenance.Write([data], $"mise run ilc:objects-measure -- --runs {runs}{(options["--subject"] is { } one ? $" --subject {one}" : "")} {step}", subjects.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")),
            [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/objects-measure.cs", "ilc/warm"]);
        Console.WriteLine(data);
    }
});

// Каждый повтор начинает с пустого кеша, поэтому ни одна правка не находит в нём себя из прошлого.
static List<string> Edits(Subject subject, int run)
{
    List<string> rows = [];
    var cache = Host.At("artifacts/ilc/cache-measure");
    Host.Delete(cache);
    var edits = Daily.Edits(subject);

    // Правка тела, как и любая другая, для выпускной сборки стоит столько же, сколько сборка с нуля.
    var release = Copy(subject, "measure-release");
    edits[1].Apply(release, []);
    Add("release", () => Separate.Publish(release, subject, cache, release: true));
    Host.Delete(release);

    var project = Copy(subject, "measure");
    Dictionary<string, string> originals = [];
    edits[0].Apply(project, originals);
    Add("first", () => Separate.Publish(project, subject, cache));
    foreach (var edit in edits.Skip(1))
    {
        edits[0].Apply(project, originals);
        Separate.Publish(project, subject, cache);
        edit.Apply(project, originals);
        Add(edit.Name, () => Separate.Publish(project, subject, cache));
    }

    // Чужая правка того же тела уже лежит в кеше, поэтому у второй копии своя: число другое.
    var other = Copy(subject, "measure-worktree");
    var file = Path.Combine(other, subject.Edited);
    File.WriteAllText(file, File.ReadAllText(file).Replace(subject.From, subject.To.Replace("args.Length + 1", "args.Length + 2").Replace("a.Title != null", "a.Title != \"\"").Replace("|| _isLoading", "&& !_isLoading")));
    Add("new worktree", () => Separate.Publish(other, subject, cache));
    Host.Delete(other);
    return rows;

    void Add(string kind, Func<Published> publish)
    {
        Published built;
        long memory;
        using (var sampler = new Sampler())
        {
            built = publish();
            sampler.Dispose();
            memory = sampler.Total;
        }
        rows.Add(string.Join('\t', subject.Name, run, kind, Ilc.Number(built.Ilc), Ilc.Number(built.Link), Ilc.Number(built.Total), memory, built.Compiled.Length, Size(cache) >> 20, new FileInfo(built.Program).Length >> 20, built.Fallback));
        Console.WriteLine(rows[^1]);
    }
}

// Одни и те же объектные файлы после правки тела: своя дописывающая компоновка и обычные компоновщики.
static List<string> Links(Subject subject, int run)
{
    List<string> rows = [];
    var cache = Host.At("artifacts/ilc/cache-measure");
    var project = Copy(subject, "measure");
    Dictionary<string, string> originals = [];
    Separate.Publish(project, subject, cache);
    subject.Edit(project, apply: true);
    Separate.Publish(project, subject, cache);
    foreach (var (variant, more) in new (string, string[])[]
    {
        ("base", []), ("mold", ["-p:CppCompilerAndLinker=clang"]), ("lld", ["-p:CppCompilerAndLinker=clang", "-p:LinkerFlavor=lld"]),
        ("mold-split", ["-p:CppCompilerAndLinker=clang", "-p:StripSymbols=true"]),
    })
    {
        using var sampler = new Sampler();
        var built = Separate.Publish(project, subject, cache, again: true, more: more);
        sampler.Dispose();
        rows.Add(string.Join('\t', subject.Name, run, variant, Ilc.Number(built.Link), sampler.Total, new FileInfo(built.Program).Length >> 20));
        Console.WriteLine(rows[^1]);
    }
    return rows;
}

// Копия — корень своего репозитория, как рабочая копия git: от корня пишутся пути к исходникам.
static string Copy(Subject subject, string name)
{
    var project = Separate.Copy(subject, name);
    var root = Host.At($"artifacts/ilc/work/{name}");
    if (!Path.Exists(Path.Combine(root, ".git")))
        Host.Run("git", ["init", "-q", root]);
    return project;
}

static long Size(string folder) => Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length) : 0;
