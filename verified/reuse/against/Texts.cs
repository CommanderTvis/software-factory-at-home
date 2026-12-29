// Настоящая замена места в тексте из Relocation.cs против доказанной `replace`. Имена короткие и из немногих букв: так они чаще стоят
// рядом, внахлёст и внутри других имён.
using System.Text;
using System.Text.Json;
using Sfah.Worker.Engine;

internal static class Texts
{
    /// <summary>Сколько текстов заменены иначе, чем доказано.</summary>
    public static int Compare(int seed, int count, bool isShown, out int replaced)
    {
        var random = new Random(seed);
        var different = 0;
        replaced = 0;
        for (var at = 0; at < count; at++)
        {
            string Folder() => string.Concat(Enumerable.Range(0, random.Next(1, 4)).Select(_ => "/" + Word()));
            string Word() => string.Concat(Enumerable.Range(0, random.Next(1, 3)).Select(_ => random.Next(12) switch { 0 => "é", 1 => " ", < 7 => "a", _ => "b" }));
            var (from, to) = (Folder(), Folder());
            if (from == to)
                continue;
            var (commit, other) = (string.Concat(Enumerable.Range(0, 4).Select(_ => random.Next(2))), random.Next(3) == 0 ? "" : string.Concat(Enumerable.Range(0, 4).Select(_ => random.Next(2))));
            other = other.Length == 0 ? commit : other;
            var move = new Relocation(from, to, commit, other);
            static string Escape(string path) => JsonEncodedText.Encode(path).ToString();
            static string Slashes(string path) => Escape(path).Replace("/", "\\/", StringComparison.Ordinal);
            var names = new List<(string, string, bool)> { (from, to, true) };
            if (Escape(from) != from)
                names.Add((Escape(from), Escape(to), true));
            names.Add((Slashes(from), Slashes(to), true));
            if (commit != other)
                names.Add((commit, other, false));
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.Next(10) switch
            {
                < 3 => from, 3 => Escape(from), 4 => Slashes(from), 5 => commit, 6 => from[..random.Next(1, from.Length)], 7 => "/" + Word(), 8 => "01.\"_-\\"[random.Next(7)].ToString(), _ => Word(),
            }));
            var bytes = Encoding.UTF8.GetBytes(text);
            var ours = move.Replace(bytes) is { } moved ? Encoding.UTF8.GetString(moved) : text;
            var proven = Model.Replace(text, names);
            replaced += proven == text ? 0 : 1;
            if (ours == proven)
                continue;
            different++;
            if (isShown && different <= 5)
                Console.WriteLine($"замена {from} на {to} и {commit} на {other} в {text}: {ours}, а доказано {proven}");
        }
        return different;
    }
}
