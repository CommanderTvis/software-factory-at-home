#!/usr/bin/env dotnet
// Стоят ли чего-нибудь сверки дробных чисел: в копию кода вносится ошибка из float_planted.tsv, и её тест обязан упасть.
// dotnet run --file verified/translation/tests/float_planted.cs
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
        Answer Test(string test) => Probe.Run("cargo", ["test", "--release", "--quiet", "--test", test], folder, seconds: 600);
        foreach (var test in new[] { "float_processor", "float_il" })
            Test(test).Require();
        var planted = File.ReadLines(Path.Combine(home, "translation/tests/float_planted.tsv")).Where(line => line.Length > 0 && !line.StartsWith('#')).Select(line => line.Split('\t')).ToArray();
        foreach (var one in planted)
        {
            var (from, to) = (one[3].Replace("\\n", "\n"), one[4].Replace("\\n", "\n"));
            var path = Path.Combine(folder, "translation/src", one[2]);
            var text = File.ReadAllText(path);
            if (text.Split(from).Length != 2)
                throw new Refusal($"{one[0]}: «{from}» в {one[2]} должно встречаться один раз");
            File.WriteAllText(path, text.Replace(from, to));
            var answer = Test(one[1]);
            File.WriteAllText(path, text);
            // Ошибка сборки — не находка.
            if (answer.Code == 0 || answer.Text.Contains("could not compile", StringComparison.Ordinal))
                throw new Refusal($"{one[0]}: тест {one[1]} ошибки не нашёл\n{answer.Text}");
            Console.WriteLine($"найдена: {one[0]}");
        }
        Console.WriteLine($"внесено ошибок {planted.Length}, сверки нашли все");
    }
    finally
    {
        Host.Delete(folder);
    }
});
