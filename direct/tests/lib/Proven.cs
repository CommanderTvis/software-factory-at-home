// Проверка доказанной проверки внутри компилятора: библиотеки нет — сборки нет; метод с испорченными пересылками она отвергает,
// его собирает RyuJIT, и программа верна. Сама проверка доказана в verified/regalloc, здесь — всё, что вокруг неё.
#:include Check.cs

internal static class Proven
{
    private static readonly string[] s_kinds = ["drop", "dropleaf", "leaf", "narrow", "from", "to"];

    /// <summary>Отвергнутые методы с местом: строки, которые компилятор напечатал.</summary>
    public static string[] Lines(Report report) => [.. report.Text.Split('\n').Where(l => l.StartsWith(Proof.Refusal, StringComparison.Ordinal))];

    /// <summary>Методов по журналу должно быть столько же, сколько названо в stderr.</summary>
    public static int Refused(Report report)
    {
        var counted = report.Reasons.GetValueOrDefault(Proof.Refusal);
        var named = Lines(report).Length;
        return counted == named ? counted : throw new Refusal($"{report.Name}: в журнале отвергнутых методов {counted}, а названо {named}");
    }

    public static void Check(Compiler compiler)
    {
        Compiler With(params (string, string?)[] more) => compiler with { Environment = [.. compiler.Environment, .. more] };
        static Unit Load(string name) => Programs.Load(name) is var own ? new Unit(own.Name, own.Program, own.Recipe, own) : null!;
        // Кольца пересылок длиннее набора регистров.
        var moves = Load("moves");

        // Просили проверять, а нечем: программы быть не должно, и причина названа.
        var alien = Store.At("proven/alien.so");
        Directory.CreateDirectory(Path.GetDirectoryName(alien)!);
        File.WriteAllText(alien, "не библиотека");
        foreach (var (name, library) in new[] { ("библиотеки нет", alien + ".missing"), ("файл не библиотека", alien), ("в библиотеке нет проверки", Path.Combine(compiler.Folder, "libclrjit_unix_x64_x64.so")) })
        {
            var output = Store.At("out/moves.unproven");
            var built = With(("SFAH_DIRECT_PROVE", library)).Build(moves.Program, moves.Recipe, output);
            if (built.Outcome != Outcome.Failed || !built.Text.StartsWith("ilc: код 1\n", StringComparison.Ordinal) || !built.Text.Contains("SFAH_DIRECT_PROVE: доказанная проверка не загрузилась") || File.Exists(Path.Combine(output, "app.o")))
                throw new Refusal($"{name}: сборка обязана остановиться и сказать почему, а вышло {built.Outcome}\n{built.Text}");
            Console.WriteLine($"{name}: сборка остановлена");
        }

        var report = new Checker(With(("SFAH_DIRECT_PROVE", "1")), null, false).Check(moves);
        if (!report.Good || Refused(report) != 0)
            throw new Refusal($"moves с проверкой: {report.Outcome}\n{report.Text}\n{string.Join('\n', report.Failures)}");
        Console.WriteLine("moves: вывод верен, не отвергнут ни один метод");

        // Портится по одной пересылке в каждом методе, библиотеки среды тоже. Без проверки такая программа не работает: иначе порча ничего не значит.
        var spoiled = Load("json");
        foreach (var kind in s_kinds)
        {
            var log = Store.At($"proven/{kind}.tsv");
            var plant = ("SFAH_DIRECT_PLANT", (string?)$"{kind}:{log}");
            var bad = new Checker(With(plant), null, false).Check(spoiled);
            if (bad.Outcome != Outcome.Built || bad.Different == 0)
                throw new Refusal($"порча {kind} без проверки: программа обязана собраться и сломаться, а вышло {bad.Outcome}, разных {bad.Different}\n{bad.Text}");
            var good = new Checker(With(plant, ("SFAH_DIRECT_PROVE", "1")), null, false).Check(spoiled);
            if (!good.Good || Refused(good) == 0)
                throw new Refusal($"порча {kind} с проверкой: {good.Outcome}, отвергнуто {Refused(good)}\n{string.Join('\n', good.Failures)}");
            Console.WriteLine($"порча {kind}: без проверки программа сломана, с проверкой верна; испорчено {File.ReadLines(log).Count()}, отвергнуто {Refused(good)}");
        }
    }
}
