// Обычная консольная программа: журнал запросов в gzip с JSON в каждой строке превращается в текстовый отчёт и gzip с выборкой.
//   files make <файл.gz> <строк>        создать журнал, всегда одинаковый
//   files report <файл.gz> <папка>      отчёт на экран, выборка медленных запросов в папку
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
switch (args)
{
    case ["make", var file, var count]:
        Make(file, int.Parse(count));
        return 0;
    case ["report", var file, var folder]:
        await Report(file, folder);
        return 0;
    default:
        Console.Error.WriteLine("files make <файл.gz> <строк> | files report <файл.gz> <папка>");
        return 2;
}

static void Make(string file, int count)
{
    string[] paths = ["/", "/orders", "/orders/{0}", "/users/{0}/profile", "/search?q=term{0}", "/static/app.js"];
    using var writer = new StreamWriter(new GZipStream(File.Create(file), CompressionLevel.Fastest), new UTF8Encoding(false));
    uint state = 42;
    for (var i = 0; i < count; i++)
    {
        state = state * 1664525 + 1013904223;
        var value = (int)(state >> 8);
        var entry = new Entry(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(i * 137L), value % 5 == 0 ? "POST" : "GET",
            string.Format(paths[value % paths.Length], value % 500), value % 37 == 0 ? 500 : value % 11 == 0 ? 404 : 200, value % 900 / 3.0,
            new Client($"10.0.{value % 7}.{value % 250}", value % 3 == 0 ? "Mozilla/5.0 (X11; Linux x86_64)" : "curl/8.5"));
        writer.WriteLine(JsonSerializer.Serialize(entry, EntryJson.Default.Entry));
    }
}

static async Task Report(string file, string folder)
{
    var routes = new Dictionary<string, Statistics>();
    var clients = new HashSet<string>();
    var words = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var count = 0;
    var slow = Path.Combine(folder, "slow.txt.gz");
    using (var reader = new StreamReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress)))
    await using (var writer = new StreamWriter(new GZipStream(File.Create(slow), CompressionLevel.Fastest)))
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            var entry = JsonSerializer.Deserialize(line, EntryJson.Default.Entry)!;
            count++;
            clients.Add(entry.Client.Address);
            foreach (var word in entry.Client.Agent.Split(' ', '/', '(', ')', ';'))
            {
                if (word.Length > 0)
                    words[word] = words.GetValueOrDefault(word) + 1;
            }
            var query = entry.Path.IndexOf('?');
            var route = string.Join('/', (query < 0 ? entry.Path : entry.Path[..query]).Split('/').Select(part => part.Length > 0 && part.All(char.IsDigit) ? "{id}" : part));
            var key = $"{entry.Method} {route}";
            if (!routes.TryGetValue(key, out var statistics))
                routes.Add(key, statistics = new Statistics());
            statistics.Add(entry.Milliseconds, entry.Status);
            if (entry.Milliseconds > 280)
                await writer.WriteLineAsync($"{entry.Time:HH:mm:ss.fff}\t{entry.Method,-5}\t{entry.Path}\t{entry.Milliseconds:F1}");
        }
    }
    Console.WriteLine($"{count} requests, {clients.Count} clients");
    foreach (var (route, statistics) in routes.OrderByDescending(r => r.Value.Count).ThenBy(r => r.Key, StringComparer.Ordinal))
        Console.WriteLine($"{route,-28} {statistics}");
    foreach (var (word, number) in words.OrderBy(w => w.Key, StringComparer.Ordinal))
        Console.WriteLine($"{word}: {number}");
    // Сжатый вид зависит от библиотеки, поэтому сверяется содержимое.
    using var written = new GZipStream(File.OpenRead(slow), CompressionMode.Decompress);
    Console.WriteLine(Convert.ToHexString(SHA256.HashData(written)));
    foreach (var line in File.ReadLines("/proc/self/status").Where(line => line.StartsWith("VmHWM", StringComparison.Ordinal)))
        Console.Error.WriteLine(line);
}

internal sealed class Statistics
{
    private readonly List<double> _times = [];
    private int _errors;

    public int Count => _times.Count;

    public void Add(double time, int status)
    {
        _times.Add(time);
        if (status >= 400)
            _errors++;
    }

    public override string ToString()
    {
        _times.Sort();
        return $"{Count,7} errors {(double)_errors / Count:P1} mean {_times.Average():F2} p50 {_times[Count / 2]:F2} p99 {_times[Count * 99 / 100]:F2}";
    }
}

internal sealed record Client(string Address, string Agent);

internal sealed record Entry(DateTime Time, string Method, string Path, int Status, double Milliseconds, Client Client);

[JsonSerializable(typeof(Entry))]
internal sealed partial class EntryJson : JsonSerializerContext;
