// Проверка ограды: ни сама собой размножающаяся программа, ни тест, который запускает сам себя, не выходят за предел процессов.
#:include Check.cs

internal static class Limits
{
    private const string Restarts = "baseservices/exceptions/OutOfMemoryException/OutOfMemoryException.csproj";

    public static void Check(Unit[] units)
    {
        // Сначала сама ограда, на безвредных процессах sleep. Тест runtime идёт только если она держит.
        var flood = Run.Whole("/bin/sh", Checker.Work("limits"), new Case("", ["-c", $"i=0; while [ $i -lt {Cage.Limit * 2} ]; do sleep 30 & i=$((i+1)); done; wait"], "", []), null);
        if (!flood.End.StartsWith("process limit", StringComparison.Ordinal) || Cage.Peak > Cage.Limit)
            throw new Refusal($"ограда не держит: {flood.End}, процессов было {Cage.Peak}\n{flood.Errors}");
        Console.WriteLine($"ограда держит: {flood.End.Split(" (")[0]}, больше всего процессов и потоков сразу {Cage.Peak}");

        var unit = units.First(u => u.Program.Tests.Any(t => t.StartsWith(Restarts, StringComparison.Ordinal)));
        var index = Array.FindIndex(unit.Program.Tests, t => t.StartsWith(Restarts, StringComparison.Ordinal));
        var folder = Compiler.Stock.Reuse(unit.Program, unit.Recipe);
        Cage.Peak = 0;
        var result = Checker.Execute(unit, folder, Checker.Work("limits"), new HashSet<int>(), null, index)[index]!;
        Console.WriteLine($"{unit.Test(index)}: {result.End}, {result.Seconds:0.0} с, больше всего процессов и потоков сразу {Cage.Peak}\n{result.Output}{result.Errors}");
        if (result.End.StartsWith("process limit", StringComparison.Ordinal) || Cage.Peak > 100)
            throw new Refusal("тест размножился: защита от запуска самого себя не сработала");
    }
}
