#!/usr/bin/env dotnet
// Сверяет постоянный компилятор с чистой сборкой им же: после каждой правки программа, код выхода и сообщения должны совпасть до байта.
//   dotnet run --file direct/tests/edit.cs [-- --ilc <папка ilc>] [--filter <часть имени правки>] [--part 1/3] [--lines]
//   с --lines программа хранит номера строк для стека исключения: их сдвигает почти любая правка
//   dotnet run --file direct/tests/edit.cs -- --planted [--filter <часть имени ошибки>]   проверка обязана заметить намеренные ошибки
#:property PublishAot=false
#:include ../lib/Direct.cs
#:include edit/Edits.cs
#:include edit/Pair.cs
#:include edit/Planted.cs
#:include ../../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "dotnet run --file direct/tests/edit.cs [-- --ilc <папка>] [--filter <текст>] [--part 1/3] [--lines] [--planted]", ["--ilc", "--filter", "--part"], ["--planted", "--lines"]);
    var filter = options["--filter"] ?? "";
    if (options.Has("--planted"))
    {
        var bugs = Planted.All.Where(bug => bug.Name.Contains(filter, StringComparison.Ordinal)).ToArray();
        foreach (var bug in bugs)
        {
            var edits = bug.Edits.Select(name => Edits.All.First(edit => edit.Name == name));
            if (Check(Planted.Build(bug), [Edits.All[0], .. edits], "planted", bug.Lines).Count == 0)
                throw new Refusal($"проверка не заметила ошибку «{bug.Name}»");
            Console.WriteLine($"замечено: {bug.Name}");
        }
        Console.WriteLine($"намеренных ошибок замечено {bugs.Length} из {bugs.Length}");
        return;
    }

    var tools = options["--ilc"] is { } given ? Path.GetFullPath(given) : Direct.Tools;
    // Начинается и кончается исходным текстом: после всех правок итог обязан вернуться.
    var middle = Edits.All[1..^1].Where(edit => edit.Name.Contains(filter, StringComparison.Ordinal));
    // У каждой части своя папка: части можно запускать одновременно.
    var folder = "app";
    if (options["--part"] is { } part)
    {
        folder += "-" + part.Replace('/', '-');
        var numbers = part.Split('/').Select(int.Parse).ToArray();
        middle = middle.Where((_, i) => i % numbers[1] == numbers[0] - 1);
    }
    var wrong = Check(tools, [Edits.All[0], .. middle, Edits.All[^1]], folder, options.Has("--lines"));
    if (wrong.Count > 0)
        throw new Refusal($"не совпало с чистой сборкой: {string.Join("; ", wrong)}");
    Console.WriteLine("всё совпало с чистой сборкой");
});

// Возвращает правки, после которых постоянный компилятор дал не то, что чистая сборка.
static List<string> Check(string tools, Edit[] edits, string name, bool lines)
{
    using var pair = EditPair.Copy(tools, name, lines);
    var wrong = new List<string>();
    var refused = false;
    foreach (var edit in edits)
    {
        // После полной сборки процесс помнит программу с прошлой правкой. Возврат к исходной, чтобы её отмена не считалась частью новой правки.
        if (refused && edit.Name != Edits.All[^1].Name)
        {
            pair.Apply(Edits.All[0]);
            pair.Resident();
        }
        pair.Apply(edit);
        Compiled clean = pair.Clean(), resident = pair.Resident();
        refused = !resident.Outcome.StartsWith("update", StringComparison.Ordinal);
        // Первая сборка и возврат к исходному после полной сборки обязаны только совпасть.
        var expected = edit.From.Length == 0 || refused == edit.Full;
        var same = clean.Same(resident) && expected && !resident.Outcome.Contains("не напечатана");
        if (!same)
            wrong.Add(edit.Name);
        Console.WriteLine($"{(same ? "верно  " : "НЕВЕРНО")} {edit.Name}: {resident.Outcome}, чистая {Direct.Number(clean.Seconds)} с, эта {Direct.Number(resident.Seconds)} с");
        if (!expected)
            Console.WriteLine(edit.Full ? "        ожидалась полная сборка" : "        ожидалось обновление на месте");
        if (!same && clean.Text != resident.Text)
            Console.WriteLine($"--- чистая\n{clean.Text}\n--- эта\n{resident.Text}");
    }
    Console.WriteLine($"процесс держит {pair.Memory()} МБ");
    if (wrong.Count == 0)
        pair.Try();
    return wrong;
}
