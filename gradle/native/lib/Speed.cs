// Скорость процессора прямо сейчас. Соседи по физической машине временами отнимают у виртуальной до половины, и без проверки
// замер сравнивал бы не Gradle, а удачу.

using System.Diagnostics;

internal static class Speed
{
    private static double best = double.MaxValue;

    /// <summary>Во сколько раз одна и та же работа на всех ядрах сейчас медленнее лучшего раза.</summary>
    private static double Now()
    {
        var clock = Stopwatch.StartNew();
        Parallel.For(0, Environment.ProcessorCount, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, start =>
        {
            var x = (ulong)start + 1;
            for (var i = 0; i < 60_000_000; i++)
                x = x * 6364136223846793005 + 1442695040888963407 ^ x >> 13;
            Volatile.Write(ref sink, x);
        });
        var seconds = clock.Elapsed.TotalSeconds;
        best = Math.Min(best, seconds);
        return seconds / best;
    }

    private static ulong sink;

    /// <summary>Ждёт, пока машина не станет свободна: доделает работу и прошлый демон, и соседи. Не дождавшись, замер идёт дальше, а скорость остаётся в таблице.</summary>
    public static double Wait()
    {
        if (best == double.MaxValue)
            for (var i = 0; i < 20; i++)
                Now();
        var clock = Stopwatch.StartNew();
        double now;
        while ((now = Now()) > 1.1 && clock.Elapsed < TimeSpan.FromSeconds(40))
            Thread.Sleep(500);
        return now;
    }
}
