// Занята ли машина чем-то ещё: на занятой замер не начинается, а его условия попадают в паспорт.
using System.Globalization;

internal static class Machine
{
    /// <summary>Сколько ядер занято сейчас. Средняя загрузка для отказа не годится: она спадает минутами после того, как работа кончилась.</summary>
    public static double Busy(double seconds = 2)
    {
        var start = new Usage();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        return start.Cores();
    }

    public static string LoadAverage() => string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ').Take(3));

    public static void RequireIdle()
    {
        if (Busy() is > 0.5 and var busy)
            throw new Refusal(string.Create(CultureInfo.InvariantCulture, $"машина занята: чужая работа держит {busy:0.0} ядра, средняя загрузка {LoadAverage()}. Дождитесь её конца или добавьте --busy, если числа не нужны"));
    }

    /// <summary>Занятость с момента создания, по счётчикам ядра Linux.</summary>
    internal sealed class Usage
    {
        private readonly (double Busy, double All) _start = Read();

        public double Cores()
        {
            var (busy, all) = Read();
            return (busy - _start.Busy) / Math.Max(1, all - _start.All) * Environment.ProcessorCount;
        }

        private static (double Busy, double All) Read()
        {
            var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(double.Parse).ToArray();
            // Четвёртое и пятое поля — простой и ожидание диска.
            return (fields.Sum() - fields[3] - fields[4], fields.Sum());
        }
    }
}
