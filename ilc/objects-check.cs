#!/usr/bin/env dotnet
// Проверяет раздельную сборку: после каждой правки программа из кеша совпадает до байта с собранной с нуля и ведёт себя как выпускная.
//   mise run ilc:objects-check -- [--subject multi] [--planted [имя]] [--save]
// Без --subject проверяет multi (три сборки), lab и api, sourcegit только по имени: она долгая. С --planted собирает компиляторы с ошибками
// из ilc/planted-objects и требует, чтобы проверка их нашла. --save записывает итог с паспортом: ilc/results/objects-check.tsv или objects-planted.tsv.
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include objects/Separate.cs
#:include objects/CrossEdits.cs
#:include objects/DailyEdits.cs
#:include ../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:objects-check -- [--subject multi] [--planted] [--bug имя] [--save]", ["--subject", "--bug"], ["--planted", "--save"]);
    Ilc.Build();
    if (options.Has("--planted"))
    {
        List<string> bugs = ["bug\tdependency\tedit"];
        foreach (var patch in Directory.GetFiles(Host.At("ilc/planted-objects"), "*.patch").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(patch);
            if (options["--bug"] is { } only && only != name)
                continue;
            // Первые строки патча: какую зависимость он ломает и с какой правки начать поиск.
            var head = File.ReadLines(patch).Take(2).Select(line => line[(line.IndexOf(": ", StringComparison.Ordinal) + 2)..]).ToArray();
            var found = Planted(patch, head[1]) ?? throw new Refusal($"проверка не заметила ошибку {name}");
            Console.WriteLine($"{name}: ошибка найдена на правке «{found}»");
            bugs.Add($"{name}\t{head[0]}\t{found}");
        }
        if (options.Has("--save"))
            Save("objects-planted", bugs, "--planted --save");
        return;
    }
    Subject[] subjects = options["--subject"] is { } chosen ? [Find(chosen)] : [Cross.Subject, Lab.Subject, Subject.Find("api")];
    List<string> rows = ["subject\tedit\tsame\tbehaves\tcompiled\tunits\tfallback"];
    List<string> wrong = [];
    foreach (var subject in subjects)
        wrong.AddRange(Check(subject, rows));
    if (options.Has("--save"))
        Save(options["--subject"] is { } one ? $"objects-check-{one}" : "objects-check", rows, "--save" + (options["--subject"] is { } name ? $" --subject {name}" : ""));
    if (wrong.Count > 0)
        throw new Refusal($"разошлось: {string.Join("; ", wrong)}");
    Console.WriteLine("всё совпало со сборкой с нуля и с выпускной");
});

static Subject Find(string name) => name == Cross.Subject.Name ? Cross.Subject : Lab.Find(name);

static Edit[] Edits(Subject subject) => subject == Cross.Subject ? Cross.Edits : subject == Lab.Subject ? Lab.Edits(subject) : Daily.Edits(subject);

// Маленькие программы делятся на части почти по типу: иначе деление проверяли бы только на SourceGit.
static (string, string?)[] Parts(Subject subject) => subject == Cross.Subject || subject == Lab.Subject ? [("ILC_OBJECTS_PART", "2000")] : [];

static void Save(string name, List<string> rows, string arguments)
{
    var data = Host.At($"ilc/results/{name}.tsv");
    File.WriteAllLines(data, rows);
    Provenance.Write([data], $"mise run ilc:objects-check -- {arguments}", [], [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/objects-check.cs", "ilc/warm", "ilc/lab"]);
}

static List<string> Check(Subject subject, List<string> rows)
{
    var project = Separate.Copy(subject, $"{subject.Name}-separate");
    var release = Separate.Copy(subject, $"{subject.Name}-release");
    string cache = Host.At("artifacts/ilc/cache"), clean = Host.At("artifacts/ilc/cache-clean");
    Dictionary<string, string> originals = [], releaseOriginals = [];
    List<string> wrong = [];
    Separate.ForgetOwn(cache);
    foreach (var edit in Edits(subject))
    {
        edit.Apply(project, originals);
        var built = Separate.Publish(project, subject, cache, environment: Parts(subject));
        Separate.ForgetOwn(clean);
        var hash = built.Hash;
        var behaviour = Separate.Behaviour(built.Program, subject);
        var fresh = Separate.Publish(project, subject, clean, again: true, environment: Parts(subject));
        edit.Apply(release, releaseOriginals);
        var expected = Separate.Behaviour(Separate.Release(release, subject), subject);
        bool same = hash == fresh.Hash && built.Fallback.Length + fresh.Fallback.Length == 0, behaves = behaviour == expected;
        if (!same || !behaves)
            wrong.Add($"{subject.Name}, {edit.Name}: {(same ? "" : "файл ")}{(behaves ? "" : "поведение")}");
        rows.Add(string.Join('\t', subject.Name, edit.Name, same ? 1 : 0, behaves ? 1 : 0, built.Compiled.Length, fresh.Compiled.Length, built.Fallback));
        Console.WriteLine($"{(same ? "same" : "DIFFERENT")}\t{(behaves ? "behaves" : "BEHAVES DIFFERENTLY")}\t{rows[^1]}");
        if (!behaves)
            Console.WriteLine($"--- release\n{expected}\n--- separate\n{behaviour}");
        foreach (var unit in built.Compiled)
            Console.WriteLine($"    {unit}");
    }
    return wrong;
}

// Правка, на которой ошибку видно, или null. Исправный компилятор собирает с нуля, ошибочный берёт из кеша.
static string? Planted(string patch, string first)
{
    Ilc.Fetch();
    var name = Path.GetFileNameWithoutExtension(patch);
    string tools = Host.At($"artifacts/ilc/planted/{name}"), cache = Host.At("artifacts/ilc/cache"), clean = Host.At("artifacts/ilc/cache-clean");
    Host.Run("git", ["-C", Ilc.Source, "apply", "--whitespace=nowarn", patch]);
    try
    {
        Ilc.Compile($"artifacts/ilc/planted/{name}", "ilc-planted-objects");
    }
    finally
    {
        Host.Run("git", ["-C", Ilc.Source, "apply", "-R", "--whitespace=nowarn", patch]);
    }
    File.Delete(Path.Combine(tools, "clang-objects"));
    File.CreateSymbolicLink(Path.Combine(tools, "clang-objects"), "ilc");
    Host.Copy(Path.GetDirectoryName(Ilc.TypeLoader)!, Path.Combine(tools, "separate"));

    var subject = Cross.Subject;
    var project = Separate.Copy(subject, "multi-separate");
    Dictionary<string, string> originals = [];
    Separate.ForgetOwn(cache);
    // Ошибки только в том, что берётся из кеша, поэтому объектные файлы пакетов у исправного и ошибочного компилятора общие.
    (string, string?)[] environment = [.. Parts(subject), ("ILC_OBJECTS_COMPILER", "planted")];
    (string, string?)[] broken = [.. environment, ("ILC_OBJECTS_TOOLS", tools + "/")];
    try
    {
        foreach (var edit in Cross.Edits.Where(edit => edit.Name == first).Concat(Cross.Edits.Skip(1).Where(edit => edit.Name != first)))
        {
            // Каждая правка начинается с исходного текста, собранного тем же компилятором.
            Cross.Edits[0].Apply(project, originals);
            Separate.Publish(project, subject, cache, environment: broken);
            edit.Apply(project, originals);
            string hash;
            try
            {
                hash = Separate.Publish(project, subject, cache, environment: broken).Hash;
            }
            catch (Refusal)
            {
                // Программа даже не собралась: это тоже видно.
                return edit.Name;
            }
            Separate.ForgetOwn(clean);
            if (hash != Separate.Publish(project, subject, clean, again: true, environment: environment).Hash)
                return edit.Name;
        }
        return null;
    }
    finally
    {
        Host.Delete(tools);
        Separate.ForgetOwn(cache);
    }
}
