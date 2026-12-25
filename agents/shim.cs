#!/usr/bin/env dotnet
// Обёртка, которая стоит в PATH вместо dotnet, sfah, pnpm и прочих. Записывает вызов и запускает настоящую программу.
// Собирается в один машинный файл (AOT), чтобы не прибавлять к каждому вызову запуск среды .NET. Имя программы — имя файла обёртки.
// Настройки лежат рядом с папкой обёртки, в conf.json: в переменных среды агент увидел бы, что его измеряют.
//
// Вызов внутри другого записанного вызова только отмечается: его время и CPU уже принадлежат внешнему.
#:property PublishAot=true
#:property AllowUnsafeBlocks=true
#:property InvariantGlobalization=true

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

const string Outer = "TOOL_OUTER";
var name = Path.GetFileName(Environment.ProcessPath!);
using var conf = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../conf.json")));
string Setting(string key) => conf.RootElement.GetProperty(key).GetString()!;
var real = conf.RootElement.GetProperty("real").GetProperty(name).GetString()!;
var log = Setting("log");
var id = $"{Environment.ProcessId}-{DateTime.UtcNow.Ticks:x}";

if (Environment.GetEnvironmentVariable(Outer) is { Length: > 0 } outer)
{
    Append(w => { w.WriteString("ev", "nested"); w.WriteString("outer", outer); Call(w); });
    var argv = new string?[args.Length + 2];
    argv[0] = real;
    args.CopyTo(argv, 1);
    Native.execv(real, argv);
    return 127;
}

var folder = Directory.GetCurrentDirectory();
var (repo, before) = Tree();
Append(w => { w.WriteString("ev", "start"); Call(w); w.WriteString("repo", repo); w.WriteString("tree", before); });

var cpu = Path.Combine(Setting("cpu"), "cpuacct.usage");
var memory = Path.Combine(Setting("memory"), "memory.stat");
foreach (var group in new[] { Setting("cpu"), Setting("memory") })
    File.WriteAllText(Path.Combine(group, "cgroup.procs"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
var cpuBefore = Usage();
var start = new ProcessStartInfo(real, args) { UseShellExecute = false };
start.Environment[Outer] = id;
var clock = Stopwatch.StartNew();
using var child = Process.Start(start)!;
var cut = "";
void Stop(PosixSignalContext context)
{
    cut = context.Signal.ToString();
    context.Cancel = true;
    Native.kill(child.Id, context.Signal == PosixSignal.SIGINT ? 2 : 15);
}
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
long peak = 0;
while (!child.WaitForExit(100))
    peak = Math.Max(peak, Resident());
clock.Stop();
var used = Usage() - cpuBefore;
var ended = Now();
var (_, after) = Tree();
Append(w =>
{
    w.WriteString("ev", "end");
    w.WriteString("ended", ended);
    w.WriteNumber("code", child.ExitCode);
    w.WriteNumber("wall", Math.Round(clock.Elapsed.TotalSeconds, 3));
    w.WriteNumber("cpu", Math.Round(used / 1e9, 3));
    w.WriteNumber("peak_mb", peak >> 20);
    w.WriteString("tree", after);
    w.WriteString("cut", cut);
});
return child.ExitCode;

string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
long Usage() => long.Parse(File.ReadAllText(cpu), CultureInfo.InvariantCulture);

long Resident()
{
    foreach (var line in File.ReadLines(memory))
        if (line.StartsWith("total_rss ", StringComparison.Ordinal))
            return long.Parse(line.AsSpan(10), CultureInfo.InvariantCulture);
    return 0;
}

void Call(Utf8JsonWriter w)
{
    w.WriteString("tool", name);
    w.WriteString("cwd", Directory.GetCurrentDirectory());
    w.WriteStartArray("args");
    foreach (var arg in args)
        w.WriteStringValue(arg);
    w.WriteEndArray();
}

void Append(Action<Utf8JsonWriter> write)
{
    using var buffer = new MemoryStream();
    using (var w = new Utf8JsonWriter(buffer))
    {
        w.WriteStartObject();
        w.WriteString("id", id);
        w.WriteString("at", Now());
        write(w);
        w.WriteEndObject();
    }
    buffer.WriteByte((byte)'\n');
    // Одна запись одним вызовом write с O_APPEND. FileMode.Append в .NET лишь переходит в конец файла, и одновременные вызовы затирали бы друг друга.
    var line = buffer.ToArray();
    var file = Native.open(log, 0x1 | 0x40 | 0x400 | 0x80000, 0x1A4);
    Native.write(file, line, line.Length);
    Native.close(file);
}

// Хеш всех файлов, которые git не пропускает, считает сам git по копии индекса: индекс агента не меняется.
(string Repo, string Tree) Tree()
{
    var top = Git(folder, null, "rev-parse", "--show-toplevel") is { Length: > 0 } found ? found : Setting("repo");
    var index = Git(top, null, "rev-parse", "--path-format=absolute", "--git-path", "index");
    var copy = Path.Combine(Path.GetDirectoryName(log)!, $"index-{id}");
    try
    {
        if (File.Exists(index))
            File.Copy(index, copy, true);
        Git(top, copy, "add", "-A");
        return (top, Git(top, copy, "write-tree"));
    }
    finally
    {
        File.Delete(copy);
    }
}

static string Git(string folder, string? index, params string[] arguments)
{
    var start = new ProcessStartInfo("/usr/bin/git", arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
    if (index is not null)
        start.Environment["GIT_INDEX_FILE"] = index;
    using var git = Process.Start(start)!;
    git.StandardInput.Close();
    var errors = git.StandardError.ReadToEndAsync();
    var text = git.StandardOutput.ReadToEnd().Trim();
    git.WaitForExit();
    return git.ExitCode == 0 ? text : "";
}

internal static partial class Native
{
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int execv(string path, string?[] argv);
    [LibraryImport("libc", SetLastError = true)]
    public static partial int kill(int pid, int signal);
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int open(string path, int flags, int mode);
    [LibraryImport("libc", SetLastError = true)]
    public static partial nint write(int file, byte[] data, nint size);
    [LibraryImport("libc", SetLastError = true)]
    public static partial int close(int file);
}
