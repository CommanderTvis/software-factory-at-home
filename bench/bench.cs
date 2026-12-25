#!/usr/bin/env dotnet
// Стенд: время, CPU, память и диск сборки C# в N worktree одновременно.
//
// Все процессы замера, включая серверы сборки, живут в одной cgroup с пределом памяти.
// Нужны Linux с cgroup v1 (память и cpuacct) и права root. Как читать числа, сказано в bench/README.md.
// Запуск через mise run bench: стенд собирается заранее, чтобы его собственные серверы сборки не жили во время замера.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Toml.cs
#:include lib/Shell.cs
#:include lib/Repo.cs
#:include lib/Session.cs
#:include lib/Results.cs

using System.Runtime.InteropServices;

return Provenance.Run(() =>
{
    var options = Options.Parse(args);
    if (options is null)
        return;
    var log = new Journal(options);
    var cgroup = new Cgroup(options.Cap);
    // Прерванный стенд не оставляет после себя серверов.
    void Interrupted(PosixSignalContext _)
    {
        cgroup.Kill();
        Environment.Exit(130);
    }
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupted);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Interrupted);
    try
    {
        foreach (var name in options.Repos)
        {
            var repo = new Repo(name, options.Work);
            repo.Prepare(options.Counts.Max());
            var disk = WarmUp(repo);
            var stopped = new HashSet<string>();
            foreach (var n in options.Counts)
                foreach (var number in Enumerable.Range(1, options.Sessions))
                    foreach (var variant in options.Variants.Where(v => !stopped.Contains(v)))
                    {
                        var session = new Session(options, cgroup, repo, variant, n, number, log);
                        var status = session.FitsDisk(disk) ? session.Run() : "disk";
                        log.Commit(repo);
                        if (status == "failed")
                            throw new Refusal($"{name} {variant}, N={n}: шаг не состоялся, числам этого прогона верить нельзя");
                        if (status is "oom" or "timeout" or "disk")
                        {
                            // Дальше будет только хуже: этот вариант с большим N не запускается.
                            stopped.Add(variant);
                            Console.Error.WriteLine($"{name} {variant}: остановлен на N={n}, {status}");
                        }
                    }
        }
    }
    finally
    {
        cgroup.Close();
    }

    // Один прогон без записи: пакеты NuGet скачаны, SDK и пакеты лежат в страничном кэше на счету стенда.
    double WarmUp(Repo repo)
    {
        Shell.Output("sync");
        File.WriteAllText("/proc/sys/vm/drop_caches", "3");
        var session = new Session(options with { Rounds = 0 }, cgroup, repo, options.Variants[0], 1, 0, null);
        var status = session.Run();
        return status == "ok" ? session.Disk : throw new Refusal($"{repo.Name}: прогрев закончился со статусом {status}");
    }
});
