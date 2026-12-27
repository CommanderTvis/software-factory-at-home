// Калибровка: фиксированная работа на одном ядре, на всех ядрах, с памятью, с файлами и с запуском процессов.
// Она не исправляет результаты. Она говорит, та ли это машина и тихо ли на ней: время каждой работы сравнивается
// с эталоном из baseline.toml, а правила допуска записаны там до замера. Вне допуска прогон помечается недействительным.
using System.Diagnostics;
using System.Globalization;

internal sealed record Workload(string Name, double Reference, double Tolerance, double Seconds)
{
    public bool Inside => Math.Abs(Seconds / Reference - 1) <= Tolerance;
}

internal static class Calibration
{
    /// <summary>
    /// Все работы, с эталонами и допусками из baseline.toml. Перед заходом пишет на диск то, что осталось от прошлого прогона,
    /// и каждая работа идёт три раза: в данные попадает медиана. Это измерение машины, результат им не исправляется.
    /// </summary>
    public static Workload[] Measure(Baseline baseline, string scratch)
    {
        Directory.CreateDirectory(scratch);
        Sync();
        return
        [
            Timed("cpu-one", baseline, () => Spin(200_000_000)),
            Timed("cpu-all", baseline, () => Parallel.For(0, Environment.ProcessorCount, _ => Spin(200_000_000))),
            Timed("memory", baseline, () => Touch(256 << 20)),
            Timed("files", baseline, () => Files(Path.Combine(scratch, "files"))),
            Timed("process", baseline, () => Starts(60)),
        ];
    }

    private static Workload Timed(string name, Baseline baseline, Action work)
    {
        var (reference, tolerance) = baseline.Calibration[name];
        var times = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            work();
            times.Add(watch.Elapsed.TotalSeconds);
        }
        times.Sort();
        return new Workload(name, reference, tolerance, times[1]);
    }

    /// <summary>Сброс грязных страниц на диск: иначе запись прошлого прогона замедлит работу с файлами.</summary>
    private static void Sync()
    {
        using var process = Process.Start(new ProcessStartInfo("sync") { UseShellExecute = false })!;
        process.WaitForExit();
    }

    /// <summary>Целочисленный генератор, без обращений к памяти: только такт процессора.</summary>
    private static ulong Spin(long iterations)
    {
        ulong x = 88172645463325252UL, sum = 0;
        for (long i = 0; i < iterations; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            sum += x & 0xFF;
        }
        return sum;
    }

    /// <summary>Запись и чтение массива по порядку: пропускная способность памяти.</summary>
    private static long Touch(long bytes)
    {
        var array = new long[bytes / sizeof(long)];
        for (var i = 0; i < array.Length; i++)
            array[i] = i;
        long sum = 0;
        foreach (var value in array)
            sum += value;
        return sum;
    }

    /// <summary>Создать и удалить много мелких файлов: метаданные файловой системы.</summary>
    private static void Files(string directory)
    {
        Directory.CreateDirectory(directory);
        var block = new byte[4096];
        for (var i = 0; i < 2000; i++)
            File.WriteAllBytes(Path.Combine(directory, i.ToString(CultureInfo.InvariantCulture)), block);
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>Запуски одной и той же короткой программы: стоимость создания процесса.</summary>
    private static void Starts(int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var process = Process.Start(new ProcessStartInfo("/bin/true") { UseShellExecute = false })!;
            process.WaitForExit();
        }
    }
}
