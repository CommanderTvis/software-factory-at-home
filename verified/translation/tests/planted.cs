#!/usr/bin/env dotnet
// Стоят ли чего-нибудь сверки определений: в копию кода вносится ошибка из planted.tsv, и сверка обязана её найти.
// dotnet run --file verified/translation/tests/planted.cs
#:include ../../../scripts/lib/Probe.cs

return Host.Script(() =>
{
    var home = Host.At("verified");
    var folder = Directory.CreateTempSubdirectory("sfah-planted-").FullName;
    try
    {
        // Отдельная рабочая область из одного раздела, чтобы не задеть настоящую.
        Host.Copy(Path.Combine(home, "translation"), Path.Combine(folder, "translation"));
        File.Copy(Path.Combine(home, "Cargo.lock"), Path.Combine(folder, "Cargo.lock"));
        File.WriteAllText(Path.Combine(folder, "Cargo.toml"), File.ReadAllText(Path.Combine(home, "Cargo.toml")).Replace("\"reuse\", \"regalloc\", \"translation\"", "\"translation\""));
        var answers = Path.Combine(folder, "answers.txt");
        Probe.Run("dotnet", ["run", "--file", Path.Combine(home, "translation/tests/runtime.cs"), "--", answers, "3000", "1"], seconds: 600).Require();
        Answer Test(string test) => test == "processor"
            ? Probe.Run("cargo", ["test", "--release", "--quiet", "--test", "processor"], folder, seconds: 600)
            : Probe.Run("cargo", ["run", "--release", "--quiet", "--", "il", answers], folder, seconds: 600);
        foreach (var test in new[] { "processor", "runtime" })
            Test(test).Require();
        var planted = File.ReadLines(Path.Combine(home, "translation/tests/planted.tsv")).Where(line => line.Length > 0 && !line.StartsWith('#')).Select(line => line.Split('\t')).ToArray();
        foreach (var one in planted)
        {
            var path = Path.Combine(folder, "translation/src", one[2]);
            var text = File.ReadAllText(path);
            if (text.Split(one[3]).Length != 2)
                throw new Refusal($"{one[0]}: «{one[3]}» в {one[2]} должно встречаться один раз");
            File.WriteAllText(path, text.Replace(one[3], one[4]));
            var answer = Test(one[1]);
            File.WriteAllText(path, text);
            // Ошибка сборки — не находка.
            if (answer.Code == 0 || answer.Text.Contains("could not compile", StringComparison.Ordinal))
                throw new Refusal($"{one[0]}: сверка {one[1]} ошибки не нашла\n{answer.Text}");
            Console.WriteLine($"найдена: {one[0]}");
        }
        Console.WriteLine($"внесено ошибок {planted.Length}, сверки нашли все");
    }
    finally
    {
        Host.Delete(folder);
    }
});
