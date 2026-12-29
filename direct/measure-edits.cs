#!/usr/bin/env dotnet
// Сколько идёт сборка после правки, если компилятор остался в памяти: от IL до программы, без csc.
//   dotnet run --file direct/measure-edits.cs [-- --runs 7] [--subject имя] [--busy]
// Данные с паспортом: direct/results/edit.tsv. Строки «clean build» это полная сборка тем же компилятором без постоянного процесса.
// С --busy мерит и на занятой машине, но не записывает.
#:property PublishAot=false
#:include lib/Direct.cs
#:include ../ilc/lib/Ilc.cs
#:include bench/lib/Machine.cs
#:include tests/edit/Edits.cs
#:include tests/edit/Pair.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "dotnet run --file direct/measure-edits.cs [-- --runs 7] [--subject имя] [--busy]", ["--runs", "--subject"], ["--busy"]);
    var runs = int.Parse(options["--runs"] ?? "7", CultureInfo.InvariantCulture);
    var subjects = options["--subject"] is { } name ? [Subject.Find(name)] : Subject.All;
    string[] code = [.. Direct.Code, "ilc/lib", "ilc/subjects"];
    if (!options.Has("--busy"))
    {
        Provenance.Require(code);
        Machine.RequireIdle();
    }
    Direct.Build(dev: false);
    var load = Machine.LoadAverage();
    const string Header = "program\tedit\trun\tseconds\tmethods\tsame";
    var rows = new List<string>();
    var memory = new List<string>();
    foreach (var subject in subjects)
    {
        var project = Ilc.Prepare(subject);
        subject.Edit(project, apply: false);
        using var pair = new EditPair(Direct.Tools, project, subject.Assembly);
        Edit start = new("", "", "") { File = subject.Edited };
        pair.Apply(start);
        // Эта пара запусков наполняет кэши диска и разобранных библиотек, она не считается.
        pair.Clean();
        pair.Resident();
        foreach (var edit in Edits(subject))
        {
            pair.Apply(edit);
            var clean = pair.Clean();
            for (var run = 1; run <= runs; run++)
            {
                pair.Apply(edit);
                Add("clean build", run, pair.Clean(), clean, "all");
                var changed = pair.Resident();
                Add(edit.Name, run, changed, clean, changed.Outcome.StartsWith("update", StringComparison.Ordinal) ? changed.Outcome.Split(' ')[2] : "all");
                pair.Apply(start);
                pair.Resident();
            }
        }
        memory.Add($"{subject.Name} {pair.Memory()}");

        void Add(string edit, int run, Compiled result, Compiled clean, string methods)
        {
            if (result.Code != 0)
                throw new Refusal($"{subject.Name}: {result.Text}");
            var number = edit == "clean build" ? rows.Count(row => row.StartsWith($"{subject.Name}\tclean build\t", StringComparison.Ordinal)) + 1 : run;
            rows.Add($"{subject.Name}\t{edit}\t{number}\t{Direct.Number(result.Seconds)}\t{methods}\t{(result.Same(clean) ? 1 : 0)}");
            Console.WriteLine(rows[^1] + "\t" + result.Outcome);
        }
    }
    if (options.Has("--busy"))
        return;
    var data = Host.At("direct/results/edit.tsv");
    var replaced = subjects.Select(s => s.Name).ToHashSet();
    string[] kept = File.Exists(data) ? [.. File.ReadLines(data).Skip(1).Where(line => !replaced.Contains(line.Split('\t')[0]))] : [];
    File.WriteAllLines(data, [Header, .. kept, .. rows]);
    Provenance.Write([data], $"dotnet run --file direct/measure-edits.cs -- --runs {runs}{(options["--subject"] is { } only ? $" --subject {only}" : "")}",
        subjects.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")),
        [("sdk", Direct.Sdk), ("ilc", Direct.Version), ("resident_mb", string.Join(", ", memory)), ("load", $"{load} в начале, {Machine.LoadAverage()} в конце")], code, append: kept.Length > 0);
    Console.WriteLine(data);
});

static Edit[] Edits(Subject subject) => subject.Name switch
{
    "hello" => [new("text", "Hello, World!", "Hello, there!")],
    "api" => [new("text", "Walk the dog", "Walk the cat"), new("request handler", subject.From, subject.To)],
    _ => [new("method body", subject.From, subject.To) { File = subject.Edited }],
};
