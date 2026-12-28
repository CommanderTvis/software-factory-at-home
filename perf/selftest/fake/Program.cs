// Подделка sfah для проверки самого замера: те же команды (check, status, stop), демон и очередь запросов в папке дома.
// Это не sfah и не его поведение. Программа нужна, чтобы замер находил заданные отклонения: переменная FAKE_PLANT выбирает одно.
//   clean    ничего
//   delay50  демон ждёт 50 мс на каждый запрос
//   work10   на 10 % больше работы в демоне
//   leak     демон оставляет 20 МБ на каждый запрос
//   miss10   каждый десятый запрос промахивается в кэше: +1 с
//   wrong    ошибка в файле проверяется как «ошибок нет»: быстро и неверно
// Работа на запрос — 40 мс на проект (запуск клиента на .NET шумит на десятки миллисекунд, 10 % должны быть больше шума), демон стартует 0.3 с. Ответы те же, что у sfah, для проверок замера.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal static class Program
{
    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int dup2(int oldFd, int newFd);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    private static readonly List<byte[]> s_leak = [];

    private static int Main(string[] args)
    {
        var home = Environment.GetEnvironmentVariable("SFAH_HOME") ?? throw new InvalidOperationException("нет SFAH_HOME");
        var plant = Environment.GetEnvironmentVariable("FAKE_PLANT") ?? "clean";
        Directory.CreateDirectory(Path.Combine(home, "req"));
        Directory.CreateDirectory(Path.Combine(home, "run"));
        if (args is ["daemon"])
        {
            Detach();
            Daemon(home, plant);
            return 0;
        }
        return args.FirstOrDefault() switch
        {
            "status" => Status(home),
            "stop" => Stop(home),
            "check" => Check(home),
            _ => Usage(),
        };
    }

    /// <summary>Демон не должен держать трубы замера: иначе читатель вывода ждал бы его конца. Как у настоящего sfah.</summary>
    private static void Detach()
    {
        // Унаследованные трубы закрываем все, не только 0–2: первая версия держала лишние и зависла замер.
        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            if (int.TryParse(Path.GetFileName(entry), out var fd) && fd > 2 && new FileInfo(entry).LinkTarget is { } target && target.StartsWith("pipe:", StringComparison.Ordinal))
                close(fd);
        }
        var null_ = open("/dev/null", 2);
        dup2(null_, 0);
        dup2(null_, 1);
        dup2(null_, 2);
    }

    private static string PidFile(string home) => Path.Combine(home, "run", "daemon.pid");

    private static Process Running(string home)
    {
        if (!File.Exists(PidFile(home)))
            return null;
        try
        {
            var process = Process.GetProcessById(int.Parse(File.ReadAllText(PidFile(home)), CultureInfo.InvariantCulture));
            return process.HasExited ? null : process;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static int Status(string home)
    {
        var process = Running(home);
        Console.WriteLine(process is null
            ? "the daemon is not running: sfah check or a build starts it"
            : $"the daemon is running, pid {process.Id}; memory {process.WorkingSet64 / (1 << 20)} of 4021 MB (1%)");
        return 0;
    }

    private static int Stop(string home)
    {
        if (Running(home) is { } process)
        {
            process.Kill();
            process.WaitForExit();
        }
        File.Delete(PidFile(home));
        Console.WriteLine("the daemon is stopped");
        return 0;
    }

    private static int Check(string home)
    {
        if (Running(home) is null)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath, ["daemon"]) { UseShellExecute = false };
            Process.Start(start);
            Thread.Sleep(300);
            for (var i = 0; i < 200 && Running(home) is null; i++)
                Thread.Sleep(10);
        }
        var directory = Directory.GetCurrentDirectory();
        var projects = File.Exists("Generated.slnx") ? Regex.Matches(File.ReadAllText("Generated.slnx"), "<Project Path").Count : 0;
        var broken = Directory.EnumerateFiles(directory, "Broken*.cs", SearchOption.AllDirectories).Any();
        var id = Guid.NewGuid().ToString("N");
        var request = Path.Combine(home, "req", id + ".req");
        File.WriteAllText(request + ".tmp", $"{projects} {(broken ? 1 : 0)}");
        File.Move(request + ".tmp", request);
        var output = Path.Combine(home, "req", id + ".out");
        var watch = Stopwatch.StartNew();
        while (!File.Exists(output) && watch.Elapsed < TimeSpan.FromSeconds(120))
            Thread.Sleep(2);
        var lines = File.ReadAllLines(output);
        File.Delete(output);
        Console.WriteLine(lines[1]);
        return int.Parse(lines[0], CultureInfo.InvariantCulture);
    }

    private static void Daemon(string home, string plant)
    {
        File.WriteAllText(PidFile(home), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        var requests = 0;
        while (true)
        {
            foreach (var request in Directory.EnumerateFiles(Path.Combine(home, "req"), "*.req"))
            {
                var parts = File.ReadAllText(request).Split(' ');
                File.Delete(request);
                var projects = int.Parse(parts[0], CultureInfo.InvariantCulture);
                var broken = parts[1] == "1";
                requests++;
                var (exit, text) = Answer(projects, broken, plant, requests);
                var output = Path.Combine(home, "req", Path.GetFileNameWithoutExtension(request) + ".out");
                File.WriteAllLines(output + ".tmp", [exit.ToString(CultureInfo.InvariantCulture), text]);
                File.Move(output + ".tmp", output);
            }
            Thread.Sleep(2);
        }
    }

    private static (int Exit, string Text) Answer(int projects, bool broken, string plant, int requests)
    {
        if (plant == "delay50")
            Thread.Sleep(50);
        var work = projects * 40.0 * (plant == "work10" ? 1.10 : 1.0);
        Spin(work);
        if (plant == "leak")
        {
            var block = new byte[20 << 20];
            for (var i = 0; i < block.Length; i += 4096)
                block[i] = 1;
            s_leak.Add(block);
        }
        if (plant == "miss10" && requests % 10 == 0)
            Thread.Sleep(1000);
        if (broken && plant != "wrong")
            return (1, $"error CS0029: Cannot implicitly convert type 'string' to 'int' in {projects} projects");
        return (0, $"no errors; checked Generated.slnx; projects {projects}, from cache 0, {work / 1000:0.000} s");
    }

    private static void Spin(double milliseconds)
    {
        var watch = Stopwatch.StartNew();
        ulong x = 1;
        while (watch.Elapsed.TotalMilliseconds < milliseconds)
            x = x * 6364136223846793005UL + 1442695040888963407UL;
        _ = x;
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: fake-sfah check | status | stop");
        return 2;
    }
}
