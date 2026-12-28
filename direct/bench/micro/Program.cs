// Набор маленьких замеров одной программой. Каждый замер запускается отдельным процессом: micro run <имя> <выборок> <мс на выборку>.
// Время — процессорное время процесса в тактах: чужая работа и частота ядра его почти не меняют, а потоки сборщика мусора в нём есть.
// Строка ответа: имя, вызовов в выборке, такты на вызов, наносекунды, часы к процессорному времени, байты на вызов, контрольная сумма.
// Каждый вызов обязан вернуть одну и ту же контрольную сумму: по ней сверяются компиляторы, а расхождение внутри процесса — ошибка.
using System.Diagnostics;
using System.Globalization;
using Shared;

namespace Micro;

/// <summary>Замер: подготовка возвращает работу, а та свою контрольную сумму.</summary>
internal sealed record Bench(string Group, string Name, Func<Func<long>> Prepare);

internal static class Program
{
    private static readonly Bench[] s_all = [.. Collections.All, .. Strings.All, .. Queries.All, .. Json.All, .. Tasks.All, .. Memory.All, .. Numerics.All, .. Vectors.All, .. Calls.All];

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        switch (args)
        {
            case ["list"]:
                foreach (var bench in s_all)
                    Console.WriteLine($"{bench.Group}\t{bench.Name}");
                return 0;
            case ["check"]:
                foreach (var bench in s_all)
                    Console.WriteLine($"{bench.Name}\t{Once(bench):x}");
                return 0;
            case ["run", var name, var samples, var milliseconds]:
                Measure(s_all.Single(b => b.Name == name), int.Parse(samples), double.Parse(milliseconds) * 1e6);
                return 0;
            default:
                Console.Error.WriteLine("micro list | check | run <имя> <выборок> <мс на выборку>");
                return 2;
        }
    }

    private static long Once(Bench bench)
    {
        var work = bench.Prepare();
        var sum = work();
        return work() == sum ? sum : throw new InvalidOperationException($"{bench.Name}: второй вызов дал другую сумму");
    }

    private static void Measure(Bench bench, int samples, double target)
    {
        var work = bench.Prepare();
        var sum = work();
        // Разогрев и подбор числа вызовов: растёт, пока выборка не займёт нужное время.
        long count = 1;
        while (true)
        {
            var time = Sample(work, sum, count).Cpu;
            if (time >= target * 0.8)
                break;
            count = Math.Max(count + 1, (long)(count * Math.Min(16, target / Math.Max(time, 1))));
        }
        // Выборка, в которую попадает то одна сборка мусора, то две, прыгает: выделяющим память нужно не меньше шести поколений по 4 МБ.
        var allocated = GC.GetTotalAllocatedBytes();
        work();
        allocated = GC.GetTotalAllocatedBytes() - allocated;
        if (allocated * count > 1 << 20)
            count = Math.Max(count, Math.Min(count * 6, (6 << 22) / allocated));
        var cycles = new double[samples];
        double cpu = 0, wall = 0;
        allocated = GC.GetTotalAllocatedBytes();
        for (var i = 0; i < samples; i++)
        {
            var (c, w, tick) = Sample(work, sum, count);
            cycles[i] = c / tick / count;
            cpu += c;
            wall += w;
        }
        allocated = (GC.GetTotalAllocatedBytes() - allocated) / (count * samples);
        Array.Sort(cycles);
        // Десятая часть снизу: помехи только удлиняют выборку. Проверено на одинаковых программах, см. README.
        Console.WriteLine($"{bench.Name}\t{count}\t{cycles[samples / 10]:0.##}\t{cpu / count / samples:0.#}\t{wall / cpu:0.000}\t{allocated}\t{sum:x}");
    }

    private static (double Cpu, double Wall, double Tick) Sample(Func<long> work, long sum, long count)
    {
        var tick = Clock.Tick();
        var wall = Stopwatch.GetTimestamp();
        var cpu = Clock.Cpu();
        for (long i = 0; i < count; i++)
        {
            if (work() != sum)
                throw new InvalidOperationException("контрольная сумма изменилась между вызовами");
        }
        cpu = Clock.Cpu() - cpu;
        return (cpu, Stopwatch.GetElapsedTime(wall).TotalNanoseconds, (tick + Clock.Tick()) / 2);
    }
}

/// <summary>Повторяемые данные: одинаковые у обоих компиляторов и на любой машине.</summary>
internal struct Lcg(uint seed)
{
    private uint _state = seed;

    public uint Next()
    {
        _state = _state * 1664525 + 1013904223;
        return _state >> 3;
    }

    public int Next(int limit) => (int)(Next() % (uint)limit);

    public static int[] Ints(int count, int limit, uint seed = 1)
    {
        var random = new Lcg(seed);
        var result = new int[count];
        for (var i = 0; i < count; i++)
            result[i] = random.Next(limit);
        return result;
    }

    public static string[] Words(int count, uint seed = 1)
    {
        var random = new Lcg(seed);
        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            var letters = new char[3 + random.Next(10)];
            for (var j = 0; j < letters.Length; j++)
                letters[j] = (char)('a' + random.Next(26));
            result[i] = new string(letters);
        }
        return result;
    }
}
