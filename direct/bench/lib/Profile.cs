// Куда уходит время: perf на обеих сторонах, самые горячие функции рядом и горячие команды. Машинный код метода у обоих компиляторов.
#:include Measure.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

internal static class Profile
{
    private sealed record Symbol(string Name, ulong Address, ulong Size);

    /// <summary>Где попало время одной стороны: по функциям и по командам внутри них. Единица — такты на вызов замера, запрос или запуск программы.</summary>
    private sealed record Samples(Dictionary<string, double> Functions, Dictionary<string, Dictionary<ulong, double>> Offsets, double Total);

    private static string Perf { get; } = Environment.GetEnvironmentVariable("PERF") is { Length: > 0 } given ? given
        : (Directory.Exists("/usr/lib") ? Directory.GetDirectories("/usr/lib", "linux*tools*").Select(d => Path.Combine(d, "perf")).FirstOrDefault(File.Exists) : null)
        ?? throw new Refusal("нет perf: поставьте linux-tools или назовите программу в переменной PERF");

    public static void Show(string name, Variant[] sides, int functions, int seconds)
    {
        var programs = new string[2];
        var samples = new Samples[2];
        for (var side = 0; side < 2; side++)
            (programs[side], samples[side]) = Record(name, sides[side], seconds);
        Console.WriteLine($"{name}: {sides[0].Name} {samples[0].Total:0} тактов, {sides[1].Name} {samples[1].Total:0}, в {samples[1].Total / samples[0].Total:0.00} раза\n");
        Console.WriteLine($"{sides[0].Name,12} {sides[1].Name,12} {"разница",12}  функция, тактов на вызов");
        // Сверху то, что потеряно: функции с наибольшей разницей, а не просто самые горячие.
        var names = samples.SelectMany(s => s.Functions.Keys).Distinct().ToArray();
        double Of(int side, string function) => samples[side].Functions.GetValueOrDefault(function);
        foreach (var function in names.OrderByDescending(f => Math.Max(Of(0, f), Of(1, f))).Take(20).OrderByDescending(f => Of(1, f) - Of(0, f)))
            Console.WriteLine($"{Of(0, function),12:0} {Of(1, function),12:0} {Of(1, function) - Of(0, function),12:+0;-0;0}  {function}");
        var hot = names.OrderByDescending(f => Of(1, f) - Of(0, f)).Where(f => samples[1].Offsets.ContainsKey(f)).Take(functions).ToArray();
        // Функция могла исчезнуть с одной из сторон, если её подставили в вызывающую: тогда рядом нужна самая горячая этой стороны.
        var shown = hot.Append(names.Where(samples[0].Offsets.ContainsKey).MaxBy(f => Of(0, f))).OfType<string>().Distinct().ToArray();
        for (var side = 0; side < 2; side++)
        {
            var symbols = Symbols(programs[side]);
            foreach (var function in shown.Where(samples[side].Offsets.ContainsKey))
                Annotate(sides[side].Name, programs[side], symbols[function], samples[side]);
        }
    }

    private static (string Program, Samples Samples) Record(string name, Variant variant, int seconds)
    {
        var data = Host.At("artifacts/direct/bench/perf.data");
        string[] record = ["record", "-q", "-F", "4000", "-e", "cpu-clock", "-o", data];
        string program;
        double total;
        if (Endpoint.All.FirstOrDefault(e => e.Name == name) is { } endpoint)
        {
            program = endpoint.Server.Build(variant);
            var load = Subject.Load.Build(Variant.Stock);
            var server = Measurement.Serve(program, 18080);
            try
            {
                Measurement.Load(load, 18080, server, endpoint, 500);
                using var perf = Process.Start(new ProcessStartInfo(Perf, [.. record, "-p", $"{server.Id}", "--", "sleep", $"{seconds}"]) { RedirectStandardError = true })!;
                total = double.Parse(Measurement.Load(load, 18080, server, endpoint, seconds * 1000)[1]);
                perf.WaitForExit();
            }
            finally
            {
                Measurement.Stop(server);
            }
        }
        else if (name == "files")
        {
            program = Subject.Files.Build(variant);
            var folder = Directory.CreateDirectory(Host.At("artifacts/direct/bench/out")).FullName;
            var answer = Probe.Run(Subject.Load.Build(Variant.Stock),
                ["start", "1", $"{Measurement.Core}", "exit", program, "report", Measurement.Log(), folder, "--", Perf, .. record, "--", program, "report", Measurement.Log(), folder]).Require();
            // Первый запуск обычный и даёт такты, второй под perf.
            total = double.Parse(answer.Split('\n')[0].Split('\t')[2]) * 1e6;
        }
        else
        {
            program = Subject.Micro.Build(variant);
            var answer = Probe.Run(Perf, [.. record, "--", Measurement.Taskset, "-c", $"{Measurement.Core}", program, "run", name, "5", $"{seconds * 200}"], environment: Measurement.Memory);
            total = double.Parse(answer.Require().Split('\n').First(line => line.StartsWith(name + "\t", StringComparison.Ordinal)).Split('\t')[2]);
        }
        return (program, Parse(data, program, total));
    }

    private static Samples Parse(string data, string program, double total)
    {
        var functions = new Dictionary<string, double>();
        var offsets = new Dictionary<string, Dictionary<ulong, double>>();
        var count = 0;
        var file = Path.GetFileName(program);
        // Ошибки perf script не нужны: он предупреждает, что нет символов ядра.
        foreach (var line in Host.Output("/bin/sh", "-c", $"'{Perf}' script -i '{data}' -F comm,ip,sym,symoff,dso 2>/dev/null").Split('\n'))
        {
            var match = Regex.Match(line, @"^\s*\S.*?\s+([0-9a-f]+) (.*?)(?:\+0x([0-9a-f]+))? \((.*)\)\s*$");
            if (!match.Success || line.TrimStart().StartsWith("taskset", StringComparison.Ordinal))
                continue;
            count++;
            var module = match.Groups[4].Value;
            var own = Path.GetFileName(module) == file;
            var symbol = match.Groups[2].Value;
            var name = own ? symbol : module.StartsWith('[') ? "ядро и vdso" : $"{symbol} ({Path.GetFileName(module)})";
            functions[name] = functions.GetValueOrDefault(name) + 1;
            if (own && match.Groups[3].Success)
            {
                if (!offsets.TryGetValue(name, out var inside))
                    offsets.Add(name, inside = []);
                var offset = ulong.Parse(match.Groups[3].Value, NumberStyles.HexNumber);
                inside[offset] = inside.GetValueOrDefault(offset) + 1;
            }
        }
        if (count == 0)
            throw new Refusal("perf не собрал ни одной выборки");
        var unit = total / count;
        return new Samples(functions.ToDictionary(p => p.Key, p => p.Value * unit), offsets.ToDictionary(p => p.Key, p => p.Value.ToDictionary(o => o.Key, o => o.Value * unit)), total);
    }

    /// <summary>Функции программы. Имена одинаковы у обоих компиляторов: их даёт ILC.</summary>
    private static Dictionary<string, Symbol> Symbols(string program)
    {
        var all = Host.Output("nm", "-n", "-S", "--defined-only", program).Split('\n').Select(line => line.Split(' '))
            .Where(p => p.Length >= 3 && p[^2] is "t" or "T" or "W" or "w")
            .Select(p => new Symbol(p[^1], ulong.Parse(p[0], NumberStyles.HexNumber), p.Length > 3 ? ulong.Parse(p[1], NumberStyles.HexNumber) : 0)).ToArray();
        var result = new Dictionary<string, Symbol>();
        for (var i = 0; i < all.Length; i++)
        {
            var size = all[i].Size;
            // Без размера в таблице функция тянется до следующей.
            for (var next = i + 1; size == 0 && next < all.Length; next++)
                size = all[next].Address - all[i].Address;
            result.TryAdd(all[i].Name, all[i] with { Size = size });
        }
        return result;
    }

    private static (ulong Address, string Text)[] Code(string program, Symbol symbol) =>
    [
        .. Host.Output("objdump", "-d", "--no-show-raw-insn", "-M", "intel", $"--start-address=0x{symbol.Address:x}", $"--stop-address=0x{symbol.Address + symbol.Size:x}", program).Split('\n')
            .Select(line => Regex.Match(line, @"^\s*([0-9a-f]+):\s+(.*?)\s*$")).Where(m => m.Success).Select(m => (ulong.Parse(m.Groups[1].Value, NumberStyles.HexNumber), m.Groups[2].Value)),
    ];

    private static string Summary((ulong Address, string Text)[] code, Symbol symbol) =>
        $"{symbol.Size} байт, {code.Length} команд, вызовов {code.Count(c => c.Text.StartsWith("call", StringComparison.Ordinal))}, обращений к кадру {code.Count(c => Regex.IsMatch(c.Text, @"\[r[sb]p[+\-\]]"))}";

    /// <summary>Горячие команды с соседями, остальное пропущено.</summary>
    private static void Annotate(string side, string program, Symbol symbol, Samples samples)
    {
        var code = Code(program, symbol);
        var inside = samples.Offsets[symbol.Name];
        // Таймер прерывает уже следующую команду: время обычно принадлежит той, что стоит строкой выше.
        var hot = code.Select(c => inside.GetValueOrDefault(c.Address - symbol.Address) / samples.Total * 100).ToArray();
        Console.WriteLine($"\n{side}: {symbol.Name}, {Summary(code, symbol)}. Слева процент времени замера, он может стоять на команду ниже виновницы");
        // Порог от времени самой функции: у серверов время размазано, и доля от целого у каждой команды мала.
        var edge = hot.Sum() * 0.03;
        var last = -1;
        for (var i = 0; i < code.Length; i++)
        {
            if (Enumerable.Range(Math.Max(0, i - 4), Math.Min(code.Length, i + 5) - Math.Max(0, i - 4)).All(near => hot[near] < edge))
                continue;
            if (last != i - 1)
                Console.WriteLine("            ...");
            last = i;
            Console.WriteLine($"{(hot[i] >= 0.05 || hot[i] >= edge ? hot[i].ToString("0.00") : ""),6}  {code[i].Address - symbol.Address,5:x}  {code[i].Text}");
        }
    }

    public static void Disassemble(string pattern, Subject subject, Variant[] sides)
    {
        // Привычное Тип.Метод превращается в имя ILC, звёздочка — что угодно.
        var search = new Regex(Regex.Escape(pattern).Replace(@"\.", "[._]+").Replace(@"\*", ".*"), RegexOptions.IgnoreCase);
        var programs = sides.Select(subject.Build).ToArray();
        var symbols = programs.Select(Symbols).ToArray();
        var names = symbols.SelectMany(s => s.Keys).Distinct().Where(name => search.IsMatch(name)).Order(StringComparer.Ordinal).ToArray();
        if (names.Length == 0)
            throw new Refusal($"в {subject.Name} нет метода {pattern}: он мог быть подставлен в вызывающий");
        foreach (var name in names.Take(8))
        {
            for (var side = 0; side < 2; side++)
            {
                if (!symbols[side].TryGetValue(name, out var symbol))
                {
                    Console.WriteLine($"\n{sides[side].Name}: {name} отдельно не существует\n");
                    continue;
                }
                var code = Code(programs[side], symbol);
                Console.WriteLine($"\n{sides[side].Name}: {name}, {Summary(code, symbol)}\n");
                foreach (var (address, text) in code)
                    Console.WriteLine($"{address - symbol.Address,6:x}  {text}");
            }
        }
        if (names.Length > 8)
            Console.WriteLine($"\nЕщё подходят, уточните имя:\n{string.Join('\n', names.Skip(8).Take(40))}");
    }
}
