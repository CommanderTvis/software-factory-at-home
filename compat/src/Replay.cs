using System.Security.Cryptography;
using System.Text;

namespace Sfah.Compat;

/// <summary>
/// Повторяет одно сохранённое расхождение много раз на каждом варианте и считает разные результаты.
/// Если тот же набор результатов даёт и стоковый csc, дело не в патчах, а в его собственной нестабильности.
/// </summary>
internal static class Replay
{
    public static int Run(string work, string kept, Options options)
    {
        var name = Path.GetFileName(kept.TrimEnd('/'));
        var sdk = name.Split('-')[0];
        var command = new CscCommand("", name, File.ReadAllText(Path.Combine(kept, "cwd")), []);
        var output = Path.Combine(work, "run", $"replay-{name}", "out");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);

        // Испорченные файлы в проекте уже удалены, вместо них берутся сохранённые копии. Путь попадает в PDB, но он у всех вариантов один.
        var copies = Directory.GetFiles(kept, "*.cs").ToDictionary(f => Path.GetFileName(f)!);
        var args = File.ReadAllLines(Path.Combine(kept, "args.rsp"))
            .Select(a => copies.TryGetValue(Path.GetFileName(a.Trim('"')), out var copy) ? $"\"{copy}\"" : a)
            .Select(a => System.Text.RegularExpressions.Regex.Replace(a, @"(?<="")[^""]*/run/[^/""]+/out(?=[/""])", output)).ToArray();

        var all = new Dictionary<string, HashSet<string>>();
        foreach (var variant in options.Get("variants", "stock,clean,patched,traced").Split(','))
        {
            using var compiler = new Compiler(work, sdk, variant, server: options.Get("server", 1) == 1);
            var results = new Dictionary<string, int>();
            for (var i = 0; i < options.Get("times", 20); i++)
            {
                var result = compiler.Run(command, args, output);
                var text = $"{result.ExitCode}\n{result.Output}\n{string.Join('\n', result.Files)}";
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];
                results[hash] = results.GetValueOrDefault(hash) + 1;
            }
            all[variant] = [.. results.Keys];
            Console.WriteLine($"{name} {variant}: {string.Join(", ", results.OrderByDescending(r => r.Value).Select(r => $"{r.Key} ×{r.Value}"))}");
        }
        return all.Values.SelectMany(v => v).Distinct().Count() == 1 ? 0 : 1;
    }
}
