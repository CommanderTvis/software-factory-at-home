// Сборка и запуск воркера Kotlin и разговор с ним. Протокол тот же, что у воркера Roslyn.
#:include ../lib/Subjects.cs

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
    private const string Repository = "https://maven-central.storage-download.googleapis.com/maven2/";

    /// <summary>JVM воркера: память под три больших модуля, короткие заголовки объектов, лишнее возвращается системе в простое.</summary>
    private static readonly string[] Jvm =
    [
        "-Xmx3g", "-Xss4m", "-XX:+UseG1GC", "-XX:+UseCompactObjectHeaders", "-XX:G1PeriodicGCInterval=5000", "-XX:MaxHeapFreeRatio=30", "-XX:MinHeapFreeRatio=10",
        "-XX:+UseStringDeduplication", "--enable-native-access=ALL-UNNAMED", "--sun-misc-unsafe-memory-access=allow",
    ];

    private static string[] Scripts => [Host.At("kotlin/worker/plan.init.gradle"), Host.At("kotlin/worker/inputs.init.gradle")];

    /// <summary>Компилирует воркер, если его исходники изменились. Возвращает путь классов.</summary>
    public static string Build()
    {
        var root = Host.At("kotlin/worker/src");
        var sources = Directory.GetFiles(root, "*.java", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var jars = Jars();
        var target = Path.Combine(Subject.Work, "worker", Host.Hash(root, sources)[..16]);
        if (!Directory.Exists(target))
        {
            var temporary = $"{target}.{Environment.ProcessId}";
            Host.Run(Path.Combine(Subject.Java(Subject.GradleJdk), "bin/javac"), ["-proc:none", "-d", temporary, "-cp", string.Join(':', jars), .. sources]);
            Directory.Move(temporary, target);
        }
        return string.Join(':', [target, .. jars]);
    }

    private static string[] Jars()
    {
        var folder = Path.Combine(Subject.Work, "jars");
        Directory.CreateDirectory(folder);
        using var client = new HttpClient();
        return [.. JsonNode.Parse(File.ReadAllText(Host.At("kotlin/worker/jars.json")))!.AsObject().Select(jar =>
        {
            var file = Path.Combine(folder, jar.Key);
            var expected = (string)jar.Value!["sha256"]!;
            if (!File.Exists(file))
            {
                var content = client.GetByteArrayAsync(Repository + (string)jar.Value["path"]!).GetAwaiter().GetResult();
                if (Convert.ToHexStringLower(SHA256.HashData(content)) != expected)
                    throw new Refusal($"{jar.Key}: сумма не совпала с закреплённой");
                File.WriteAllBytes(file, content);
            }
            return file;
        })];
    }

    /// <summary>Команда запуска. Воркер живёт, пока открыт его stdin.</summary>
    public static (string Program, string[] Arguments, (string, string)[] Environment) Command(string classpath, string cache, string pipe, params string[] extra) =>
        (Path.Combine(Subject.Java(Subject.GradleJdk), "bin/java"),
            [.. Jvm, "-cp", classpath, "sfah.kotlin.Main", "--pipe", pipe, "--cache", cache, .. Scripts.SelectMany(s => new[] { "--script", s }), .. extra],
            [("GRADLE_USER_HOME", Path.Combine(Subject.Work, "gradle"))]);

    public static Reply Check(string pipe, string root, IEnumerable<string> gradle, bool verbose = false) => Send(pipe, new JsonObject
    {
        ["op"] = "check", ["root"] = root, ["args"] = new JsonArray([.. gradle.Select(a => (JsonNode)a)]), ["javaHome"] = Subject.Java(Subject.GradleJdk), ["verbose"] = verbose,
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
