// Сравнение двух запусков. Всё, что приводится к одному виду перед сравнением, перечислено здесь.
#:include Run.cs

using System.Text;
using System.Text.RegularExpressions;

internal enum Verdict
{
    Same,
    /// <summary>Различаются только кадры стека: у компиляторов встроены разные методы. Верность кадров проверяется по сборке без встраивания.</summary>
    Frames,
    Different,
}

internal static partial class Compare
{
    // 1. Смещение внутри метода в строке стека: код методов разный.
    [GeneratedRegex(@"(?m)^(\s+at .*?) \+ 0x[0-9a-f]+(?=\r?$|\))")]
    private static partial Regex Offset { get; }

    // Кадр без имени метода (заглушка, которую создал сам компилятор): место в файле у каждой сборки своё.
    [GeneratedRegex(@"(?m)^(\s+at app!<BaseAddress>)\+0x[0-9a-f]+")]
    private static partial Regex Nameless { get; }

    // Время запуска, которое печатает общий каркас тестов runtime.
    [GeneratedRegex(@"\b\d\d/\d\d/20(2[6-9]|[3-9]\d) \d\d:\d\d:\d\d\b")]
    private static partial Regex Now { get; }

    // 2. Рабочая папка запуска: у каждой программы своя.
    // 3. Номер потока и процесса не выводит ни одна наша программа, поэтому они не трогаются.
    [GeneratedRegex(@"^\s+at .*$")]
    private static partial Regex Frame { get; }

    /// <summary>Вид, в котором сравниваются выводы.</summary>
    public static string Normal(string text, params string[] folders)
    {
        text = Now.Replace(Nameless.Replace(Offset.Replace(text, "$1"), "$1"), "<now>");
        foreach (var folder in folders)
            text = text.Replace(folder, "<work>");
        return text;
    }

    public static Verdict Of(Result stock, string[] stockFolders, Result ours, string[] ourFolders)
    {
        var verdict = Verdict.Same;
        foreach (var (left, right) in new[] { (stock.Output, ours.Output), (stock.Errors, ours.Errors), (stock.End, ours.End) })
        {
            var one = Normal(left, stockFolders);
            var two = Normal(right, ourFolders);
            if (one == two)
                continue;
            if (Skeleton(one) != Skeleton(two))
                return Verdict.Different;
            verdict = Verdict.Frames;
        }
        return verdict;
    }

    /// <summary>Текст, в котором каждый стек заменён одной строкой.</summary>
    private static string Skeleton(string text)
    {
        var result = new StringBuilder();
        var inside = false;
        foreach (var line in text.Split('\n'))
        {
            var frame = Frame.IsMatch(line);
            if (!frame)
                result.Append(line).Append('\n');
            else if (!inside)
                result.Append("<stack>\n");
            inside = frame;
        }
        return result.ToString();
    }

    private static List<string[]> Stacks(string text)
    {
        var result = new List<string[]>();
        var current = new List<string>();
        foreach (var line in text.Split('\n').Append(""))
            if (Frame.IsMatch(line))
                current.Add(line.Trim());
            else if (current.Count > 0)
            {
                result.Add([.. current]);
                current.Clear();
            }
        return result;
    }

    /// <summary>Верны ли стеки проверяемой программы: каждый должен быть частью полного стека, снятого без встраивания, в том же порядке.
    /// Без встраивания пропадают кадры, из которых ушли хвостовым вызовом: такой кадр должен быть хотя бы в стеке эталона.</summary>
    public static bool FramesHold(Result plain, string[] plainFolders, Result stock, string[] stockFolders, Result ours, string[] ourFolders)
    {
        foreach (var (full, usual, part) in new[] { (plain.Output, stock.Output, ours.Output), (plain.Errors, stock.Errors, ours.Errors), (plain.End, stock.End, ours.End) })
        {
            var one = Stacks(Normal(full, plainFolders));
            var other = Stacks(Normal(usual, stockFolders));
            var two = Stacks(Normal(part, ourFolders));
            if (one.Count != two.Count || other.Count != two.Count)
                return false;
            for (var i = 0; i < one.Count; i++)
            {
                var at = 0;
                foreach (var frame in two[i])
                {
                    var next = Array.IndexOf(one[i], frame, at) + 1;
                    if (next == 0 && Array.IndexOf(other[i], frame) < 0)
                        return false;
                    at = Math.Max(at, next);
                }
            }
        }
        return true;
    }

    /// <summary>Первые отличия строками «- эталон, + проверяемый».</summary>
    public static string Diff(Result stock, string[] stockFolders, Result ours, string[] ourFolders, int limit = 12)
    {
        var text = new StringBuilder();
        foreach (var (name, left, right) in new[] { ("итог", stock.End, ours.End), ("stdout", stock.Output, ours.Output), ("stderr", stock.Errors, ours.Errors) })
        {
            var one = Normal(left, stockFolders).Split('\n');
            var two = Normal(right, ourFolders).Split('\n');
            if (one.SequenceEqual(two))
                continue;
            var start = one.Zip(two).TakeWhile(p => p.First == p.Second).Count();
            var tail = one.Reverse().Zip(two.Reverse()).Take(Math.Min(one.Length, two.Length) - start).TakeWhile(p => p.First == p.Second).Count();
            text.AppendLine($"      {name}, строка {start + 1}:");
            foreach (var line in one[start..^tail].Take(limit / 2))
                text.AppendLine("      - " + Short(line));
            foreach (var line in two[start..^tail].Take(limit / 2))
                text.AppendLine("      + " + Short(line));
        }
        return text.ToString();
    }

    private static string Short(string line) => line.Length > 200 ? line[..200] + "…" : line;
}
