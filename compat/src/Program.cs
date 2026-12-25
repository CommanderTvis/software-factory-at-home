using System.Runtime.InteropServices;
using Sfah.Compat;

// compat diff   <папка> <SDK> [--runs N] [--jobs N] [--seed N] [--variants patched,traced] [--only проект] [--number прогон]
// compat api    <папка> <SDK>
// compat depth  <папка> <SDK> [--variants stock,clean,patched]
// compat replay <папка> <сохранённое расхождение> [--times N]
// compat suites <отчёты стокового> <отчёты патченого>
// compat perf   <папка> <SDK> [--repeat N]
// <папка> — рабочая папка, которую наполнили скрипты compat/*.sh.
if (args.Length < 3)
{
    Console.Error.WriteLine("compat diff|api|depth|replay|suites|perf <папка> <SDK> [параметры]");
    return 2;
}

// .NET 10 по SIGTERM завершает процесс сразу, а запущенные серверы компиляции должны закрыться вместе с ним.
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Environment.Exit(143));
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => Environment.Exit(130));

var options = new Options(args.Skip(3).ToArray());
return args[0] switch
{
    "diff" => new Differ(args[1], args[2], options).Run(),
    "api" => PublicApi.Compare(args[1], args[2]),
    "suites" => Suites.Compare(args[1], args[2]),
    "depth" => Depth.Compare(args[1], args[2], options),
    "replay" => Replay.Run(args[1], args[2], options),
    "perf" => new Perf(args[1], args[2], options).Run(),
    _ => 2,
};

internal sealed class Options(string[] args)
{
    public string Get(string name, string fallback)
    {
        var index = Array.IndexOf(args, "--" + name);
        return index >= 0 ? args[index + 1] : fallback;
    }

    public int Get(string name, int fallback) => int.Parse(Get(name, fallback.ToString()));
}
