using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Micro;

internal static partial class Strings
{
    private static readonly string s_text = string.Join(' ', Lcg.Words(1500)) + " error 17 at 2026-01-15, user_7@example.com;";
    private static readonly string s_cyrillic = string.Concat(Enumerable.Repeat("Привет, мир! Hello, world! ", 60));
    private static readonly string s_lines = string.Join('\n', Lcg.Ints(300, 100000).Select((v, i) => $"{i};{v};name{v % 17};{v / 7.0:0.00}"));

    public static readonly Bench[] All =
    [
        new("strings", "concat", () => { var words = Lcg.Words(500); return () => Concat(words); }),
        new("strings", "string_builder", () => { var words = Lcg.Words(500); return () => Build(words); }),
        new("strings", "split_parse", () => () => SplitParse(s_lines)),
        new("strings", "span_parse", () => () => SpanParse(s_lines)),
        new("strings", "replace", () => () => Replace(s_text)),
        new("strings", "index_of", () => () => IndexOf(s_text)),
        new("strings", "char_loop", () => () => CharLoop(s_text)),
        new("strings", "equals_hash", () => { var words = Lcg.Words(500); var copies = words.Select(w => new string(w.AsSpan())).ToArray(); return () => EqualsHash(words, copies); }),
        new("strings", "to_upper_trim", () => { var words = Lcg.Words(300).Select(w => "  " + w + " ").ToArray(); return () => Upper(words); }),
        new("strings", "parse_numbers", () =>
        {
            var ints = Lcg.Ints(300, 1 << 28).Select(v => v.ToString()).ToArray();
            var doubles = Lcg.Ints(300, 1 << 28).Select(v => (v / 1000.0).ToString()).ToArray();
            return () => Parse(ints, doubles);
        }),
        new("strings", "format_int", () => () => FormatInt(500)),
        new("strings", "format_double", () => () => FormatDouble(200)),
        new("strings", "interpolation", () => { var words = Lcg.Words(200); return () => Interpolate(words); }),
        new("strings", "utf8", () => () => Utf8(s_cyrillic)),
        new("strings", "guid_date_format", () => () => GuidDate(100)),
        new("strings", "regex_generated", () => () => Matches(Generated(), s_text)),
        new("strings", "regex_interpreted", () => { var regex = new Regex(@"\b([a-z])\w*\1\b"); return () => Matches(regex, s_text); }),
    ];

    [GeneratedRegex(@"\b([a-z])\w*\1\b")]
    private static partial Regex Generated();

    private static long Concat(string[] words)
    {
        long sum = 0;
        for (var i = 2; i < words.Length; i++)
        {
            var text = words[i] + "-" + words[i - 1];
            sum += text.Length + string.Concat(text, words[i - 2])[^1];
        }
        return sum;
    }

    private static long Build(string[] words)
    {
        var builder = new StringBuilder();
        foreach (var word in words)
            builder.Append(word).Append(',').Append(word.Length).Append(' ');
        builder.Insert(5, "abc").Replace("ab", "x");
        var text = builder.ToString();
        return text.Length * 1000L + text[100];
    }

    private static long SplitParse(string text)
    {
        long sum = 0;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(';');
            sum += int.Parse(parts[1]) + parts[2].Length;
        }
        return sum;
    }

    private static long SpanParse(string text)
    {
        long sum = 0;
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOf('\n');
            var line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            line = line[(line.IndexOf(';') + 1)..];
            sum += int.Parse(line[..line.IndexOf(';')]);
        }
        return sum;
    }

    private static long Replace(string text) => text.Replace('a', 'b').Replace("er", "[er]").Replace("zz", "").Length;

    private static long IndexOf(string text)
    {
        long sum = text.IndexOf("example", StringComparison.Ordinal) + text.IndexOf('@') + text.IndexOfAny(['#', ';', '$']) + text.LastIndexOf(' ');
        for (var at = text.IndexOf('q'); at >= 0; at = text.IndexOf('q', at + 1))
            sum += at;
        return sum + (text.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
    }

    private static long CharLoop(string text)
    {
        long vowels = 0, hash = 17;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is 'a' or 'e' or 'i' or 'o' or 'u')
                vowels++;
            else if (char.IsLetterOrDigit(c))
                hash = hash * 31 + c;
        }
        return hash ^ vowels;
    }

    private static long EqualsHash(string[] words, string[] copies)
    {
        long sum = 0;
        for (var i = 1; i < words.Length; i++)
        {
            if (words[i] == copies[i])
                sum++;
            if (words[i] == copies[i - 1])
                sum += 1000;
            sum += string.CompareOrdinal(words[i], copies[i - 1]) > 0 ? 1 : 0;
            // Хеш строк в каждом процессе свой, в сумму входит только равенство.
            if (words[i].GetHashCode() == copies[i].GetHashCode())
                sum += 3;
        }
        return sum;
    }

    private static long Upper(string[] words)
    {
        long sum = 0;
        foreach (var word in words)
        {
            var text = word.Trim().ToUpperInvariant();
            sum += text[0] + (text.StartsWith("AB", StringComparison.Ordinal) ? 100 : 0) + text.PadLeft(12, '.').Length + text[1..].Length;
        }
        return sum;
    }

    private static long Parse(string[] ints, string[] doubles)
    {
        long sum = 0;
        foreach (var text in ints)
            sum += int.Parse(text);
        double total = 0;
        foreach (var text in doubles)
            total += double.Parse(text);
        return sum ^ BitConverter.DoubleToInt64Bits(total);
    }

    private static long FormatInt(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            sum += (i * 7919).ToString().Length;
            sum += (i * 31).ToString("x8")[7];
        }
        return sum;
    }

    private static long FormatDouble(int count)
    {
        long sum = 0;
        for (var i = 1; i <= count; i++)
        {
            sum += (i / 7.0).ToString().Length;
            sum += (i * 1.37).ToString("F2")[0];
        }
        return sum;
    }

    private static long Interpolate(string[] words)
    {
        long sum = 0;
        for (var i = 0; i < words.Length; i++)
        {
            var text = $"[{i:D4}] {words[i]}: {i * 3} of {words.Length} ({words[i].Length > 5})";
            sum += text.Length + text[^2];
        }
        return sum;
    }

    private static long Utf8(string text)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(text.Length));
        var length = Encoding.UTF8.GetBytes(text, buffer);
        long sum = length;
        foreach (var value in buffer.AsSpan(0, length))
            sum = sum * 3 + value;
        sum += Encoding.UTF8.GetString(buffer, 0, length).Length;
        ArrayPool<byte>.Shared.Return(buffer);
        return sum;
    }

    private static long GuidDate(int count)
    {
        long sum = 0;
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < count; i++)
        {
            var date = start.AddMinutes(i * 1234);
            sum += date.ToString("O")[9] + date.ToString("yyyy-MM-dd HH:mm").Length + DateTime.Parse(date.ToString("O"), null, System.Globalization.DateTimeStyles.RoundtripKind).DayOfYear;
            sum += Guid.Parse(new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11).ToString()).ToString("N")[7];
        }
        return sum;
    }

    private static long Matches(Regex regex, string text)
    {
        long sum = 0;
        for (var match = regex.Match(text); match.Success; match = match.NextMatch())
            sum = sum * 3 + match.Index + match.Length;
        return sum;
    }
}
