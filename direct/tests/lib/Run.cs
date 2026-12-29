// Запуск готовой программы: вывод, код, предел времени и деление вывода по тестам.
#:include Toolchain.cs
#:include Cage.cs

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>Чем кончился тест или вся программа. End — итог теста либо код выхода.</summary>
internal sealed record Result(string Output, string Errors, string End, double Seconds);

/// <summary>Один запуск программы без своих тестов: аргументы, ввод и переменные.</summary>
internal sealed record Case(string Name, string[] Arguments, string Input, string[] Variables);

/// <summary>Собирает ли отдельный поток мусор во время работы. Counts — сколько вышло сборок поколений 0, 1, 2 и уплотняла ли последняя полная.</summary>
internal sealed class Stress
{
    public long Gen0, Gen1, Gen2, Compacting, Processes, Unknown;

    public static readonly (string, string?)[] Environment = [("DOTNET_GCgen0size", "10000"), ("DOTNET_GCConserveMemory", "9"), ("DOTNET_gcConcurrent", "0")];

    public void Add(string file)
    {
        if (!File.Exists(file) || File.ReadAllText(file).Split(' ') is not { Length: 4 } parts)
        {
            // Процесс кончился раньше первой сборки, упал или стресс в нём не включился: молча это не засчитывается.
            Interlocked.Increment(ref Unknown);
            return;
        }
        lock (this)
        {
            Gen0 += long.Parse(parts[0]);
            Gen1 += long.Parse(parts[1]);
            Gen2 += long.Parse(parts[2]);
            Compacting += long.Parse(parts[3]);
            Processes++;
        }
        File.Delete(file);
    }
}

internal static class Run
{
    /// <summary>Тест без новой метки дольше этого считается зависшим.</summary>
    private static readonly TimeSpan s_silence = TimeSpan.FromSeconds(60);

    /// <summary>Тест, который всё это время что-то печатает, иначе занял бы сверку навсегда.</summary>
    private static readonly TimeSpan s_longest = TimeSpan.FromSeconds(120);

    private const char Mark = '\u0001';

    /// <summary>Программа видит одну и ту же обстановку в обоих запусках. Имя файла и папка у обоих одинаковы с точностью до замены.</summary>
    private static ProcessStartInfo Start(Cage cage, string executable, string work, IEnumerable<string> arguments, IEnumerable<(string, string?)> environment)
    {
        Host.Delete(work);
        Directory.CreateDirectory(work);
        var (file, all) = cage.Wrap(executable, arguments);
        var start = new ProcessStartInfo(file, all)
        {
            WorkingDirectory = work, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
        };
        start.Environment.Clear();
        foreach (var (name, value) in (IEnumerable<(string, string?)>)[("PATH", "/usr/bin:/bin"), ("HOME", work), ("TMPDIR", work), ("LANG", "C.UTF-8"), ("TZ", "UTC"), .. environment])
            start.Environment[name] = value;
        return start;
    }

    private static string Code(Process process) => process.ExitCode > 128 && process.ExitCode < 160 ? $"signal {process.ExitCode - 128}" : $"exit {process.ExitCode}";

    /// <summary>Упёршийся в предел запуск ничему не равен, даже такому же: совпасть с эталоном он не может.</summary>
    private static string Limited => $"process limit {Cage.Limit} reached ({Guid.NewGuid():N})";

    /// <summary>Запуск программы целиком.</summary>
    public static Result Whole(string executable, string work, Case one, Stress? stress)
    {
        var counts = work + ".gc";
        var environment = one.Variables.Select(v => v.Split('=', 2)).Select(v => (v[0], (string?)v[1])).ToList();
        if (stress is not null)
            environment.AddRange([.. Stress.Environment, ("SFAH_GCSTRESS", counts)]);
        using var cage = new Cage();
        var start = Start(cage, executable, work, one.Arguments, environment);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            process.StandardInput.Write(one.Input);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
        var ended = process.WaitForExit(TimeSpan.FromSeconds(stress is null ? 120 : 600));
        if (!ended)
            process.Kill(entireProcessTree: true);
        cage.Sweep();
        Task.WaitAll([output, errors], TimeSpan.FromSeconds(10));
        stress?.Add(counts);
        return new Result(output.IsCompleted ? output.Result : "", errors.IsCompleted ? errors.Result : "", cage.Hit ? Limited : ended ? Code(process) : "timeout", watch.Elapsed.TotalSeconds);
    }

    /// <summary>Запуск программы из многих тестов. После падения продолжает со следующего, поэтому итог есть у каждого.</summary>
    /// <param name="skip">Исключённые тесты.</param>
    /// <param name="only">Единственный нужный.</param>
    public static Result?[] Tests(string executable, string work, int count, IReadOnlySet<int> skip, Stress? stress, int? only = null)
    {
        var results = new Result?[count];
        var counts = work + ".gc";
        for (var from = only ?? 0; from < count;)
        {
            List<(string, string?)> environment = [("SFAH_FROM", $"{from}"), ("SFAH_SKIP", string.Join(',', skip.Where(s => s != only)))];
            if (only is not null)
                environment.Add(("SFAH_ONLY", $"{only}"));
            if (stress is not null)
                environment.AddRange([.. Stress.Environment, ("SFAH_GCSTRESS", counts)]);
            using var cage = new Cage();
            using var process = Process.Start(Start(cage, executable, work, [], environment))!;
            process.StandardInput.Close();
            var watch = Stopwatch.StartNew();
            TimeSpan last = TimeSpan.Zero, begun = TimeSpan.Zero;
            var parts = new Dictionary<int, (StringBuilder Text, TimeSpan Begin)>();
            var ends = new Dictionary<int, (string Text, TimeSpan At)>();
            var current = -1;
            var finished = false;
            // Метка может идти сразу за строкой без перевода, поэтому ищется по всему тексту, а не по началу строк.
            var output = Task.Run(() => Read(process.StandardOutput, (kind, number, text) =>
            {
                last = watch.Elapsed;
                if (kind == 'T')
                {
                    current = number;
                    begun = last;
                    parts[number] = (new StringBuilder(text), last);
                }
                else if (kind == 'E')
                    ends[number] = (cage.Hit ? Limited : text, last);
                else if (kind == 'Z')
                    finished = true;
                else if (current >= 0)
                    parts[current].Text.Append(text);
            }));
            var errorParts = new Dictionary<int, StringBuilder>();
            var errorCurrent = -1;
            var errors = Task.Run(() => Read(process.StandardError, (kind, number, text) =>
            {
                if (kind == 'T')
                    errorParts[errorCurrent = number] = new StringBuilder(text);
                else if (kind == 'E')
                {
                    // Дальше stderr принадлежит следующему тесту.
                }
                else if (errorCurrent >= 0)
                    errorParts[errorCurrent].Append(text);
            }));
            var silence = stress is null ? s_silence : s_silence * 5;
            var longest = stress is null ? s_longest : s_longest * 5;
            var hung = false;
            while (!process.WaitForExit(200))
                if (watch.Elapsed - last > silence || watch.Elapsed - begun > longest)
                {
                    process.Kill(entireProcessTree: true);
                    hung = true;
                    break;
                }
            process.WaitForExit(5000);
            cage.Sweep();
            // Дочерний процесс теста мог унаследовать каналы и держать их.
            Task.WaitAll([output, errors], TimeSpan.FromSeconds(5));
            stress?.Add(counts);
            foreach (var (number, part) in parts.ToArray())
            {
                var end = ends.TryGetValue(number, out var known) ? known : (cage.Hit ? Limited : hung ? "timeout" : "died: " + Code(process), watch.Elapsed);
                results[number] = new Result(part.Text.ToString(), errorParts.GetValueOrDefault(number)?.ToString() ?? "", end.Item1.TrimEnd('\n'), (end.Item2 - part.Begin).TotalSeconds);
            }
            if (only is not null || finished)
                break;
            if (current < from)
            {
                // Программа упала до первого теста: это итог всех оставшихся.
                for (var i = from; i < count; i++)
                    results[i] ??= skip.Contains(i) ? null : new Result("", string.Join('\n', errorParts.Values), hung ? "timeout before the tests" : $"died before the tests: {Code(process)}", 0);
                break;
            }
            from = current + 1;
        }
        return results;
    }

    /// <summary>Разбирает поток: обычный текст отдаёт с видом '-', метки — с их буквой, номером и остатком строки. Итог теста бывает многострочным и кончается следующей меткой.</summary>
    private static void Read(StreamReader reader, Action<char, int, string> take)
    {
        var buffer = new char[8192];
        var pending = new StringBuilder();
        var insideEnd = false;
        var endNumber = 0;
        var endText = new StringBuilder();
        void Text(string text)
        {
            if (text.Length == 0)
                return;
            if (insideEnd)
                endText.Append(text);
            else
                take('-', 0, text);
        }
        while (reader.Read(buffer) is > 0 and var read)
        {
            pending.Append(buffer, 0, read);
            var text = pending.ToString();
            pending.Clear();
            while (true)
            {
                var mark = text.IndexOf(Mark);
                if (mark < 0)
                {
                    // Итог последнего теста узнаётся по следующей метке, но ждать её нечего, если строка дочитана: дальше придёт метка Z или T.
                    Text(text);
                    break;
                }
                var line = text.IndexOf('\n', mark);
                if (line < 0)
                {
                    Text(text[..mark]);
                    pending.Append(text, mark, text.Length - mark);
                    break;
                }
                Text(text[..mark]);
                if (insideEnd)
                {
                    take('E', endNumber, endText.ToString());
                    insideEnd = false;
                }
                var body = text[(mark + 1)..line];
                text = text[(line + 1)..];
                if (body.Length == 0)
                    continue;
                if (body[0] == 'Z')
                    take('Z', 0, "");
                else if (body[0] == 'T' && int.TryParse(body.AsSpan(1), out var number))
                    take('T', number, "");
                else if (body[0] == 'E' && Regex.Match(body, @"^E(\d+) ?(.*)$") is { Success: true } end)
                {
                    insideEnd = true;
                    endNumber = int.Parse(end.Groups[1].Value);
                    endText.Clear().Append(end.Groups[2].Value).Append('\n');
                }
            }
        }
        Text(pending.ToString());
        if (insideEnd)
            take('E', endNumber, endText.ToString());
    }
}
