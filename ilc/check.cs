#!/usr/bin/env dotnet
// Сверяет тёплый компилятор с чистой сборкой опубликованным ILC: после каждой правки объектные файлы и сообщения должны совпасть до байта.
//   mise run ilc:check -- [--subject lab] [--ilc папка] [--planted] [--save]
// Без --subject проверяет lab всеми правками и api одной. С --planted собирает компиляторы с ошибками из ilc/planted и требует, чтобы проверка их нашла.
// --save записывает итог с паспортом: ilc/results/check.tsv или planted.tsv.
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include warm/Pair.cs
#:include ../scripts/lib/Options.cs

using System.Collections.Concurrent;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:check -- [--subject lab] [--ilc папка] [--planted] [--save]", ["--subject", "--ilc"], ["--planted", "--save"]);
    if (options.Has("--planted"))
    {
        List<string> bugs = ["bug\tedit"];
        foreach (var patch in Directory.GetFiles(Host.At("ilc/planted"), "*.patch").Order(StringComparer.Ordinal))
        {
            var found = Check(Lab.Subject, Planted.Build(patch), [], first: true);
            if (found.Count == 0)
                throw new Refusal($"проверка не заметила ошибку {Path.GetFileName(patch)}");
            Console.WriteLine($"{Path.GetFileName(patch)}: ошибка найдена на правке «{found[0]}»");
            bugs.Add($"{Path.GetFileNameWithoutExtension(patch)}\t{found[0]}");
        }
        if (options.Has("--save"))
            Save("planted", bugs, "--planted --save");
        return;
    }
    string tools;
    if (options["--ilc"] is { } given)
        tools = Path.GetFullPath(given);
    else
    {
        Ilc.Build();
        tools = Ilc.Tools;
    }
    Subject[] subjects = options["--subject"] is { } name ? [Lab.Find(name)] : [Lab.Subject, Subject.Find("api")];
    var rows = new ConcurrentBag<(int Order, string Row)>();
    var wrong = subjects.SelectMany(subject => Check(subject, tools, rows).Select(edit => $"{subject.Name}: {edit}")).ToList();
    if (wrong.Count > 0)
        throw new Refusal($"не совпало с чистой сборкой: {string.Join("; ", wrong)}");
    if (options.Has("--save"))
        Save("check", ["subject\tedit\tsame\toutcome", .. rows.OrderBy(r => r.Row.Split('\t')[0]).ThenBy(r => r.Order).Select(r => r.Row)], "--save" + (options["--subject"] is { } only ? $" --subject {only}" : ""));
    Console.WriteLine("всё совпало с чистой сборкой");
});

static void Save(string name, List<string> rows, string arguments)
{
    var data = Host.At($"ilc/results/{name}.tsv");
    File.WriteAllLines(data, rows);
    Provenance.Write([data], $"mise run ilc:check -- {arguments}", [], [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Ilc.Code, "ilc/check.cs", "ilc/warm", "ilc/lab", "ilc/planted"]);
}

// Возвращает правки, после которых тёплая сборка дала не то, что чистая. Правки делятся на дорожки, у каждой своя копия программы и свой сервер.
// С first хватает первой такой правки.
static List<string> Check(Subject subject, string tools, ConcurrentBag<(int Order, string Row)> rows, bool first = false)
{
    var lanes = subject == Lab.Subject ? 3 : 1;
    var edits = Lab.Edits(subject);
    var wrong = new ConcurrentBag<(int Order, string Name)>();
    Parallel.For(0, lanes, new ParallelOptions { MaxDegreeOfParallelism = lanes }, lane =>
    {
        using var pair = new WarmPair(subject, tools, lane);
        // Дорожка начинается с исходного текста и к нему возвращается: итог обязан совпасть и после всех правок.
        int[] order = [0, .. Enumerable.Range(1, edits.Length - 2).Where(i => i % lanes == lane), edits.Length - 1];
        var fell = false;
        foreach (var index in order)
        {
            if (first && !wrong.IsEmpty)
                break;
            var edit = edits[index];
            // После чистой сборки тёплый процесс помнит программу с прошлой правкой. Возврат к исходной, чтобы её отмена не считалась частью новой правки.
            if (fell)
            {
                pair.Apply(edits[0]);
                pair.Warm();
            }
            pair.Apply(edit);
            var clean = pair.Clean();
            var warm = pair.Warm();
            fell = index != 0 && index != edits.Length - 1 && !warm.Outcome.StartsWith("warm", StringComparison.Ordinal);
            var same = clean.Hash == warm.Hash && clean.Code == warm.Code && clean.Text == warm.Text;
            if (!same)
                wrong.Add((index, edit.Name));
            rows.Add((index, $"{subject.Name}\t{edit.Name}\t{(same ? 1 : 0)}\t{warm.Outcome.Split(' ')[0]}"));
            Console.WriteLine($"{subject.Name}\t{(same ? "same" : "DIFFERENT")}\t{Ilc.Number(clean.Seconds)}\t{Ilc.Number(warm.Seconds)}\t{edit.Name}\t{warm.Outcome}");
        }
    });
    return [.. wrong.OrderBy(w => w.Order).Select(w => w.Name).Distinct()];
}
