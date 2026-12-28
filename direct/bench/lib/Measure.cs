// Сам замер: маленькие замеры, серверы под нагрузкой, программа с файлами, запуск, размер и память.
#:include Variants.cs
#:include Rows.cs
#:include Machine.cs

using System.Diagnostics;
using System.Globalization;

/// <summary>Запрос к серверу под нагрузкой.</summary>
internal sealed record Endpoint(string Name, Subject Server, string Method, string Path, string? Body = null)
{
    public static readonly Endpoint[] All =
    [
        new("api_list", Subject.Api, "GET", "/todos"),
        new("api_by_id", Subject.Api, "GET", "/todos/3"),
        new("json_text", Subject.Json, "GET", "/text"),
        new("json_post", Subject.Json, "POST", "/orders",
            """{"id":17,"customer":"Anna van Dijk","lines":[""" + string.Join(',', Enumerable.Range(0, 12).Select(i => $$"""{"sku":"sku-{{i * 17 % 200}}","quantity":{{i + 1}}}""")) + """],"notes":"please deliver before noon \u2014 thanks"}"""),
    ];

    public string[] Load => Body is null ? [Method, Path] : [Method, Path, Body];
}

/// <param name="Rounds">Кругов, в каждом обе стороны запускаются заново.</param>
/// <param name="ServerRounds">То же для серверов и программы с файлами: их круг дольше.</param>
/// <param name="Samples">Выборок в процессе маленького замера.</param>
/// <param name="Milliseconds">Длина выборки.</param>
/// <param name="Traffic">Миллисекунд нагрузки на запрос за круг.</param>
/// <param name="Starts">Запусков программы с каждой стороны.</param>
internal sealed record Scale(int Rounds, int ServerRounds, int Samples, double Milliseconds, int Traffic, int Starts)
{
    public static readonly Scale Full = new(15, 9, 14, 2, 500, 40), Quick = new(5, 4, 10, 2, 250, 15);
}

internal sealed class Measurement(Variant[] sides, Scale scale, string filter)
{
    /// <summary>Ядро измеряемой программы. Генератор нагрузки работает на остальных.</summary>
    public const int Core = 1;

    public List<Row> Rows { get; } = [];
    public List<string> Failures { get; } = [];

    /// <summary>Занятые ядра, пока шли маленькие замеры. Сам замер занимает одно, остальное чужое.</summary>
    public double Cores { get; private set; }

    /// <summary>
    /// Молодое поколение в 4 МБ, как на обычной машине. Без этого размер берётся по кэшу L3, на сервере это сотни мегабайт,
    /// и замеры выделения памяти зависели бы от машины и почти не видели сборки мусора.
    /// </summary>
    public static readonly (string, string?)[] Memory = [("DOTNET_GCgen0size", "0x400000")];

    public void Run()
    {
        // Сборка до проверки машины, чтобы не принять её за чужую работу.
        foreach (var subject in new[] { Subject.Load, Subject.Micro, Subject.Api, Subject.Json, Subject.Files, Subject.Hello }.Where(_ => filter.Length == 0))
            subject.Build(Variant.Stock);
        Micro();
        Servers();
        Files();
        Starts();
    }

    private bool Wanted(string name) => name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    /// <summary>Программа с обеих сторон или ничего: несобранное записывается и не останавливает остальное.</summary>
    private string[]? Build(Subject subject)
    {
        var built = new string[2];
        for (var side = 0; side < 2; side++)
        {
            try
            {
                built[side] = subject.Build(sides[side]);
            }
            catch (Refusal refusal) when (side == 1)
            {
                Fail(refusal.Message);
                return null;
            }
        }
        return built;
    }

    private void Fail(string message)
    {
        Failures.Add(message);
        Console.Error.WriteLine($"ОШИБКА {message}");
    }

    public static string Taskset => "/usr/bin/taskset";

    private void Micro()
    {
        // Список берётся из исходника программы, поэтому незатронутая фильтром программа и не собирается.
        if (filter.Length > 0 && !Host.Sources(Host.At(Subject.Micro.Source)).Any(file => File.ReadLines(file).Any(line => line.Contains("new(\"", StringComparison.Ordinal) && line.Split('"') is { Length: > 3 } parts && Wanted(parts[3]) | Wanted(parts[1]))))
            return;
        if (Build(Subject.Micro) is not { } programs)
            return;
        var known = Probe.Run(programs[0], ["list"]).Require().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).Where(p => Wanted(p[1]) || Wanted(p[0])).ToArray();
        var rows = known.Select(p => new Row(p[0], p[1], "cycles")).ToArray();
        var waiting = known.Select(_ => new[] { new List<double>(), new List<double>() }).ToArray();
        var failed = new HashSet<int>();
        var usage = new Machine.Usage();
        for (var round = 0; round < scale.Rounds; round++)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (failed.Contains(i))
                    continue;
                var sums = new string[2];
                for (var j = 0; j < 2; j++)
                {
                    var side = (round + i + j) % 2;
                    var answer = Probe.Run(Taskset, ["-c", $"{Core}", programs[side], "run", rows[i].Name, $"{scale.Samples}", scale.Milliseconds.ToString(CultureInfo.InvariantCulture)], environment: Memory, seconds: 60);
                    if (answer.Code != 0)
                    {
                        Fail($"{rows[i].Name}, {sides[side].Name}: код {answer.Code}\n{string.Join('\n', answer.Text.Split('\n').Take(12))}");
                        failed.Add(i);
                        break;
                    }
                    var parts = answer.Text.Trim().Split('\t');
                    rows[i].Values[side].Add(double.Parse(parts[2]));
                    waiting[i][side].Add(double.Parse(parts[4]));
                    sums[side] = parts[6];
                }
                if (!failed.Contains(i) && sums[0] != sums[1])
                {
                    Fail($"{rows[i].Name}: другой результат, {sums[0]} и {sums[1]}");
                    failed.Add(i);
                }
            }
            Console.Error.Write($"\rкруг {round + 1} из {scale.Rounds} ");
        }
        Console.Error.WriteLine();
        Cores = usage.Cores();
        for (var i = 0; i < rows.Length; i++)
        {
            if (failed.Contains(i))
                continue;
            // Программа, которая стала ждать, по процессорному времени выглядела бы быстрой.
            if (waiting[i][1].Min() > waiting[i][0].Min() * 1.5)
                rows[i].Note = $"ждёт: по часам в {waiting[i][1].Min():0.00} раза дольше, чем работает";
            Rows.Add(rows[i]);
        }
    }

    private void Servers()
    {
        foreach (var server in new[] { Subject.Api, Subject.Json })
        {
            var endpoints = Endpoint.All.Where(e => e.Server == server && Wanted(e.Name)).ToArray();
            if (endpoints.Length == 0 || Build(server) is not { } programs)
                continue;
            var load = Subject.Load.Build(Variant.Stock);
            var rows = endpoints.ToDictionary(e => e, e => new[] { new Row("web", e.Name, "cycles"), new Row("web", e.Name, "req/s", higherIsBetter: true), new Row("web", e.Name, "p50 us"), new Row("web", e.Name, "p99 us") });
            var memory = new Row("memory", server.Name, "peak kB");
            try
            {
                for (var round = 0; round < scale.ServerRounds; round++)
                {
                    var running = new Process?[2];
                    try
                    {
                        for (var side = 0; side < 2; side++)
                            running[side] = Serve(programs[side], 18080 + side);
                        foreach (var endpoint in endpoints)
                        {
                            var bodies = new string[2];
                            for (var j = 0; j < 2; j++)
                            {
                                var side = (round + j) % 2;
                                Load(load, 18080 + side, running[side]!, endpoint, scale.Traffic / 2);
                                var numbers = Load(load, 18080 + side, running[side]!, endpoint, scale.Traffic);
                                rows[endpoint][0].Values[side].Add(double.Parse(numbers[1]));
                                rows[endpoint][1].Values[side].Add(double.Parse(numbers[0]));
                                rows[endpoint][2].Values[side].Add(double.Parse(numbers[2]));
                                rows[endpoint][3].Values[side].Add(double.Parse(numbers[3]));
                                bodies[side] = numbers[4];
                            }
                            if (bodies[0] != bodies[1])
                                throw new Refusal($"{endpoint.Name}: серверы ответили по-разному");
                        }
                        for (var side = 0; side < 2; side++)
                            memory.Values[side].Add(Peak(running[side]!));
                    }
                    finally
                    {
                        foreach (var process in running)
                            Stop(process);
                    }
                }
                foreach (var endpoint in endpoints)
                    Rows.AddRange(rows[endpoint]);
                Rows.Add(memory);
            }
            catch (Refusal refusal)
            {
                Fail(refusal.Message);
            }
        }
    }

    public static string[] Load(string load, int port, Process server, Endpoint endpoint, int milliseconds) =>
        Probe.Run(Taskset, ["-c", "2,3", load, "http", $"{port}", "16", $"{milliseconds}", $"{server.Id}", $"{Core}", .. endpoint.Load], seconds: 60).Require().Trim().Split('\t');

    public static Process Serve(string program, int port)
    {
        var start = new ProcessStartInfo(Taskset, ["-c", $"{Core}", program, "--urls", $"http://127.0.0.1:{port}"]) { WorkingDirectory = Path.GetDirectoryName(program)!, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["Logging__LogLevel__Default"] = "None";
        var process = Process.Start(start)!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        for (var i = 0; i < 1000; i++)
        {
            if (process.HasExited)
                throw new Refusal($"{program}: сервер завершился с кодом {process.ExitCode}");
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            try
            {
                socket.Connect("127.0.0.1", port);
                return process;
            }
            catch (System.Net.Sockets.SocketException)
            {
                Thread.Sleep(10);
            }
        }
        Stop(process);
        throw new Refusal($"{program}: сервер не открыл порт за 10 с");
    }

    public static void Stop(Process? process)
    {
        if (process is null)
            return;
        if (!process.HasExited)
            process.Kill();
        process.WaitForExit();
        process.Dispose();
    }

    private static double Peak(Process process) => Kilobytes(File.ReadLines($"/proc/{process.Id}/status").First(line => line.StartsWith("VmHWM", StringComparison.Ordinal)));

    private static double Kilobytes(string line) => double.Parse(line.Split(':')[1].Replace("kB", "").Trim());

    /// <summary>Журнал для программы files: создаётся один раз и всегда одинаков.</summary>
    public static string Log()
    {
        var file = Host.At("artifacts/direct/bench/log.gz");
        if (!File.Exists(file))
        {
            Probe.Run(Subject.Files.Build(Variant.Stock), ["make", file + ".new", "40000"]).Require();
            File.Move(file + ".new", file);
        }
        return file;
    }

    private void Files()
    {
        if (!Wanted("files") || Build(Subject.Files) is not { } programs)
            return;
        var folder = Directory.CreateDirectory(Host.At("artifacts/direct/bench/out")).FullName;
        string[] arguments = ["report", Log(), folder];
        Row cpu = new("programs", "files", "Mcycles"), wall = new("programs", "files", "wall ms"), memory = new("memory", "files", "peak kB");
        Pair("files", scale.ServerRounds * 2, "exit", [programs[0], .. arguments], [programs[1], .. arguments], parts =>
        {
            var side = int.Parse(parts[0]);
            wall.Values[side].Add(double.Parse(parts[1]));
            cpu.Values[side].Add(double.Parse(parts[2]));
            memory.Values[side].Add(Kilobytes(parts[5]));
        }, [cpu, wall, memory]);
    }

    private void Starts()
    {
        foreach (var subject in new[] { Subject.Hello, Subject.Api })
        {
            if (!Wanted("start_" + subject.Name) || Build(subject) is not { } programs)
                continue;
            Row time = new("start", "start_" + subject.Name, "ms"), cpu = new("start", "start_" + subject.Name, "Mcycles");
            string[] Command(int side) => subject == Subject.Hello ? [programs[side]] : [programs[side], "--urls", $"http://127.0.0.1:{18090 + side}"];
            Pair(time.Name, scale.Starts, subject == Subject.Hello ? "exit" : "http", Command(0), Command(1), parts =>
            {
                var side = int.Parse(parts[0]);
                time.Values[side].Add(double.Parse(parts[1]));
                cpu.Values[side].Add(double.Parse(parts[2]));
            }, [time, cpu]);
        }
        foreach (var subject in new[] { Subject.Hello, Subject.Micro, Subject.Api, Subject.Json, Subject.Files })
        {
            if (filter.Length > 0 && !Wanted("size") || Build(subject) is not { } programs)
                continue;
            var row = new Row("size", subject.Name, "bytes");
            for (var side = 0; side < 2; side++)
                row.Values[side].Add(Subject.Size(programs[side]));
            Rows.Add(row);
        }
    }

    /// <summary>Чередует запуски двух команд. Вывод и код выхода обязаны совпасть.</summary>
    private void Pair(string name, int count, string mode, string[] first, string[] second, Action<string[]> take, Row[] rows)
    {
        var answer = Probe.Run(Subject.Load.Build(Variant.Stock), ["start", $"{count}", $"{Core}", mode, .. first, "--", .. second], seconds: 600);
        if (answer.Code != 0)
        {
            Fail($"{name}: {answer.Text}");
            return;
        }
        var runs = answer.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).ToArray();
        if (runs.FirstOrDefault(p => p[3] != "0") is { } bad)
        {
            Fail($"{name}, {sides[int.Parse(bad[0])].Name}: код {bad[3]}\n{bad[5]}");
            return;
        }
        if (mode == "exit" && runs.Select(p => p[4]).Distinct().Count() > 1)
        {
            Fail($"{name}: программы напечатали разное");
            return;
        }
        foreach (var parts in runs)
            take(parts);
        Rows.AddRange(rows);
    }
}
