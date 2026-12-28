// Поиск метода, который наш генератор кода перевёл неверно: программа собирается раз за разом, и нашими остаются всё меньше методов.
#:include Check.cs

internal static class Bisect
{
    public static void Find(Unit unit, int? wanted, Compiler compiler)
    {
        var (stockFolder, stock) = Checker.Reference(unit);
        var skip = Checker.Skip(unit, false);
        var stockFolders = Checker.Folders(stockFolder, Checker.Work(unit.Name + ".stock"));
        var output = Store.At($"out/{unit.Name}.bisect");
        var work = Checker.Work(unit.Name + ".bisect");
        var steps = 0;

        // Возвращает номер первого теста, который разошёлся с эталоном, когда нашими скомпилированы только методы из этого диапазона.
        int? Broken(uint low, uint high)
        {
            steps++;
            var built = compiler.Build(unit.Program, unit.Recipe, output, $"{low:x8}-{high:x8}");
            if (built.Outcome != Outcome.Built)
                return -1;
            var ours = Checker.Execute(unit, output, work, skip, null, wanted);
            for (var i = 0; i < unit.Count; i++)
                if (!skip.Contains(i) && (wanted is null || wanted == i) && (stock[i] is null || ours[i] is null || Compare.Of(stock[i]!, stockFolders, ours[i]!, Checker.Folders(output, work)) == Verdict.Different))
                    return i;
            return null;
        }

        if (Broken(0, uint.MaxValue) is not { } first)
            throw new Refusal("с этим компилятором программа не отличается от эталона, искать нечего");
        var all = Checker.Methods(compiler.Log(output)).Where(m => m.Ours).Select(m => (m.Hash, m.Name)).DistinctBy(m => m.Hash).OrderBy(m => m.Hash).ToArray();
        if (all.Length == 0)
            throw new Refusal("в журнале компилятора нет ни одного метода нашего генератора");
        // Дальше смотрим на один тест: запуск короче и второй поломкой не собьёт.
        if (first >= 0 && unit.Own is null)
            wanted ??= first;
        Console.WriteLine($"{(first < 0 ? "сборка не проходит" : unit.Test(first))}; методов нашего генератора {all.Length}");
        if (Broken(1, 0) is not null)
            throw new Refusal("программа отличается от эталона и без методов нашего генератора: дело не в нём");

        // Наименьший конец, при котором диапазон от начала ломает программу: сам этот метод нужен для поломки.
        int low = 0, high = all.Length - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Broken(0, all[middle].Hash) is not null)
                high = middle;
            else
                low = middle + 1;
            Console.WriteLine($"  шаг {steps}: осталось {high - low + 1}");
        }
        var guilty = all[high];
        Console.WriteLine($"{guilty.Hash:x8} {guilty.Name}");
        if (Broken(guilty.Hash, guilty.Hash) is not null)
        {
            Console.WriteLine($"одного этого метода достаточно: SFAH_DIRECT_ONLY={guilty.Hash:x8}-{guilty.Hash:x8}, программа в {output}");
            return;
        }
        // Одного мало: ищем самый короткий диапазон, который кончается на нём.
        low = 0;
        var end = high;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Broken(all[middle].Hash, guilty.Hash) is not null)
                low = middle;
            else
                high = middle - 1;
        }
        Console.WriteLine($"{all[low].Hash:x8} {all[low].Name}");
        Console.WriteLine($"ломают только вместе, методов в диапазоне {end - low + 1}: SFAH_DIRECT_ONLY={all[low].Hash:x8}-{guilty.Hash:x8}");
    }
}
