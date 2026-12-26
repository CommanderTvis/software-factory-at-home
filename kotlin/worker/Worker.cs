// Сборка и запуск воркера Kotlin и разговор с ним. Протокол тот же, что у воркера Roslyn.
#:include ../lib/Subjects.cs
#:include ../../scripts/lib/KotlinWorker.cs

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <param name="Error">Воркер отказался отвечать: нужен Gradle.</param>
internal sealed record Reply(int ExitCode, string Output, string? Error, double Milliseconds, double PlanMilliseconds, JsonObject Raw);

internal static class Worker
{
    /// <summary>JVM воркера: память под три больших модуля, короткие заголовки объектов, лишнее возвращается системе в простое.</summary>
    private static readonly string[] Jvm =
    [
        "-Xmx3g", "-Xss4m", "-XX:+UseG1GC", "-XX:+UseCompactObjectHeaders", "-XX:G1PeriodicGCInterval=5000", "-XX:MaxHeapFreeRatio=30", "-XX:MinHeapFreeRatio=10",
        "-XX:+UseStringDeduplication", "--enable-native-access=ALL-UNNAMED", "--sun-misc-unsafe-memory-access=allow",
    ];

    /// <summary>Собирает воркер, если его исходники изменились: тот же jar, что идёт в архив. Возвращает его папку.</summary>
    public static string Build()
    {
        var target = Path.Combine(Subject.Work, "worker", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(KotlinWorker.State)))[..16]);
        if (!Directory.Exists(target))
        {
            var temporary = $"{target}.{Environment.ProcessId}";
            KotlinWorker.Assemble(temporary, Path.Combine(Subject.Work, "jars"));
            Directory.Move(temporary, target);
        }
        return target;
    }

    /// <summary>Команда запуска. Воркер живёт, пока открыт его stdin.</summary>
    public static (string Program, string[] Arguments, (string, string)[] Environment) Command(string folder, string cache, string pipe, params string[] extra) =>
        (Path.Combine(Subject.Java(Subject.GradleJdk), "bin/java"),
            [.. Jvm, "-cp", string.Join(':', Directory.GetFiles(folder, "*.jar").Order(StringComparer.Ordinal)), "sfah.kotlin.Main", "--pipe", pipe, "--cache", cache, "--script", Path.Combine(folder, "plan.init.gradle"), "--script", Path.Combine(folder, "inputs.init.gradle"), .. extra],
            [("GRADLE_USER_HOME", Path.Combine(Subject.Work, "gradle"))]);

    public static Reply Check(string pipe, string root, IEnumerable<string> gradle, bool verbose = false, bool hasty = false) => Send(pipe, new JsonObject
    {
        ["op"] = "check", ["root"] = root, ["args"] = new JsonArray([.. gradle.Select(a => (JsonNode)a)]), ["javaHome"] = Subject.Java(Subject.GradleJdk), ["verbose"] = verbose, ["hasty"] = hasty,
    });

    public static Reply Send(string pipe, JsonObject request)
    {
        using var socket = Connect(pipe);
        using var stream = new NetworkStream(socket);
        var body = Encoding.UTF8.GetBytes(request.ToJsonString());
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        stream.Write(header);
        stream.Write(body);
        stream.ReadExactly(header);
        var answer = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
        stream.ReadExactly(answer);
        var raw = JsonNode.Parse(answer)!.AsObject();
        return new((int)(double)raw["exitCode"]!, (string?)raw["output"] ?? "", (string?)raw["error"], (double?)raw["milliseconds"] ?? 0, (double?)raw["planMilliseconds"] ?? 0, raw);
    }

    /// <summary>Воркер открывает сокет не сразу после запуска.</summary>
    private static Socket Connect(string pipe)
    {
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(20))
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(pipe));
                return socket;
            }
            catch (SocketException) when (clock.Elapsed.TotalSeconds < 30)
            {
                socket.Dispose();
            }
        }
    }
}
