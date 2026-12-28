// Запускает тесты, собранные в одну программу. Перед каждым и после каждого печатает метку: по ним проверка делит вывод и узнаёт, на чём программа упала.
//   SFAH_FROM=номер   начать с этого теста
//   SFAH_ONLY=номер   только он
//   SFAH_SKIP=1,2     пропустить: исключённые списком
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal static class SfahRunner
{
    private const char Mark = '\u0001';

    public static int Run(int count, Func<int, Action> test, Action reseed)
    {
        var from = Number("SFAH_FROM", 0);
        var only = Number("SFAH_ONLY", -1);
        var skip = (Environment.GetEnvironmentVariable("SFAH_SKIP") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
        var output = Console.Out;
        var errors = Console.Error;
        var folder = Environment.CurrentDirectory;
        for (var i = from; i < count; i++)
        {
            if (skip.Contains(i) || (only >= 0 && i != only))
                continue;
            output.Write($"{Mark}T{i}\n");
            errors.Write($"{Mark}T{i}\n");
            string result;
            try
            {
                reseed();
                s_result = "ok";
                test(i)();
                result = s_result;
            }
            catch (Exception error)
            {
                result = "exception " + error;
            }
            // Тест мог подменить вывод, культуру или контекст и оставить это следующему.
            Console.SetOut(output);
            Console.SetError(errors);
            SynchronizationContext.SetSynchronizationContext(null);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            Environment.CurrentDirectory = folder;
            output.Write($"{Mark}E{i} {result}\n");
            errors.Write($"{Mark}E{i}\n");
        }
        output.Write($"{Mark}Z\n");
        output.Flush();
        // Иначе программу держали бы потоки, забытые тестами.
        Environment.Exit(0);
        return 0;
    }

    private static string s_result = "ok";

    public static void Returned(int code) => s_result = $"return {code}";
    public static void Returned(uint code) => s_result = $"return {code}";
    public static void Skipped(string reason) => s_result = "skip " + reason;
    public static void Wait(Task task) => task.GetAwaiter().GetResult();
    public static void Wait(Task<int> task) => Returned(task.GetAwaiter().GetResult());
    public static void Wait(ValueTask task) => task.AsTask().GetAwaiter().GetResult();
    public static void Wait(ValueTask<int> task) => Returned(task.AsTask().GetAwaiter().GetResult());

    /// <summary>Теория с данными из метода: каждая строка — свой итог.</summary>
    public static void Rows(System.Collections.IEnumerable rows, Action<object[]> body)
    {
        var results = new List<string>();
        foreach (var item in rows)
        {
            s_result = "ok";
            try
            {
                body((object[])item);
                results.Add(s_result);
            }
            catch (Exception error)
            {
                results.Add("exception " + error);
            }
        }
        s_result = $"{results.Count} rows: {string.Join("; ", results)}";
    }

    private static int Number(string name, int missing) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } text ? int.Parse(text, CultureInfo.InvariantCulture) : missing;
}
