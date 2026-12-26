#!/usr/bin/env dotnet
// Сверяет тёплый компилятор с чистой сборкой опубликованным ILC: после каждой правки объектные файлы и сообщения должны совпасть до байта.
//   mise run ilc:check -- [--subject lab] [--ilc папка] [--planted]
// Без --subject проверяет lab всеми правками и api одной. С --planted собирает компиляторы с ошибками из ilc/planted и требует, чтобы проверка их нашла.
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include warm/Pair.cs
#:include ../scripts/lib/Options.cs

using System.Collections.Concurrent;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:check -- [--subject lab] [--ilc папка] [--planted]", ["--subject", "--ilc"], ["--planted"]);
    if (options.Has("--planted"))
    {
        foreach (var patch in Directory.GetFiles(Host.At("ilc/planted"), "*.patch").Order(StringComparer.Ordinal))
        {
            var found = Check(Lab.Subject, Planted.Build(patch), first: true);
            if (found.Count == 0)
                throw new Refusal($"проверка не заметила ошибку {Path.GetFileName(patch)}");
            Console.WriteLine($"{Path.GetFileName(patch)}: ошибка найдена на правке «{found[0]}»");
        }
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
    var wrong = subjects.SelectMany(subject => Check(subject, tools).Select(edit => $"{subject.Name}: {edit}")).ToList();
    if (wrong.Count > 0)
        throw new Refusal($"не совпало с чистой сборкой: {string.Join("; ", wrong)}");
    Console.WriteLine("всё совпало с чистой сборкой");
});

// Возвращает правки, после которых тёплая сборка дала не то, что чистая. Правки делятся на дорожки, у каждой своя копия программы и свой сервер.
// С first хватает первой такой правки.
static List<string> Check(Subject subject, string tools, bool first = false)
{
    var lanes = subject == Lab.Subject ? 3 : 1;
    var edits = Lab.Edits(subject);
    var wrong = new ConcurrentBag<(int Order, string Name)>();
    Parallel.For(0, lanes, new ParallelOptions { MaxDegreeOfParallelism = lanes }, lane =>
    {
        using var pair = new WarmPair(subject, tools, lane);
        // Дорожка начинается с исходного текста и к нему возвращается: итог обязан совпасть и после всех правок.
        int[] order = [0, .. Enumerable.Range(1, edits.Length - 2).Where(i => i % lanes == lane), edits.Length - 1];
        foreach (var index in order)
        {
            if (first && !wrong.IsEmpty)
                break;
            var edit = edits[index];
            pair.Apply(edit);
            var clean = pair.Clean();
            var warm = pair.Warm();
            var same = clean.Hash == warm.Hash && clean.Code == warm.Code && clean.Text == warm.Text;
            if (!same)
                wrong.Add((index, edit.Name));
            Console.WriteLine($"{subject.Name}\t{(same ? "same" : "DIFFERENT")}\t{Ilc.Number(clean.Seconds)}\t{Ilc.Number(warm.Seconds)}\t{edit.Name}\t{warm.Outcome}");
        }
    });
    return [.. wrong.OrderBy(w => w.Order).Select(w => w.Name).Distinct()];
}
