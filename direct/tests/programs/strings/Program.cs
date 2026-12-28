// Строки, культуры, кодировки и регулярные выражения.
using System.Globalization;
using System.Text.RegularExpressions;

var text = "Съешь ещё этих мягких французских булок, да выпей чаю — naïve café Straße İstanbul 😀 𝒳";
Console.WriteLine($"{text.Length} {text.ToUpperInvariant()} {text.ToLowerInvariant().IndexOf("булок", StringComparison.Ordinal)}");
Console.WriteLine($"{text.Contains("CAFÉ", StringComparison.OrdinalIgnoreCase)} {text.Split(' ', ',').Length} {text.Replace("ещё", "").Length} {text.LastIndexOf('a')} {text[^2..].Length}");
Console.WriteLine(string.Concat(text.EnumerateRunes().Where(r => r.Value > 0xFFFF).Select(r => $"U+{r.Value:X} ")));
Console.WriteLine(string.Join('|', StringInfo.ParseCombiningCharacters("e\u0301a👩‍👩‍👧z")));
Console.WriteLine($"{"abc".CompareTo("abd")} {string.CompareOrdinal("a", "B") > 0} {"a".CompareTo("B")} {string.Compare("file", "FILE", StringComparison.InvariantCultureIgnoreCase)} {"\u00e9".Normalize(NormalizationForm.FormD).Length}");

Console.WriteLine("-- encodings");
foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, Encoding.Latin1, Encoding.ASCII })
{
    var bytes = encoding.GetBytes(text);
    Console.WriteLine($"{encoding.WebName} {bytes.Length} {Convert.ToHexString(bytes.AsSpan(0, 12))} {encoding.GetString(bytes) == text} {bytes.Sum(b => b)}");
}
Console.WriteLine(Encoding.UTF8.GetString([0x41, 0xC3, 0x28, 0xE2, 0x82, 0xFF, 0x42]));
try
{
    new UTF8Encoding(false, true).GetString([0xC3, 0x28]);
}
catch (DecoderFallbackException error)
{
    Console.WriteLine(error.Message);
}
Console.WriteLine($"{Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).Length} {Encoding.UTF8.GetString(Convert.FromBase64String("0L/RgNC40LLQtdGC"))}");

Console.WriteLine("-- cultures");
var moment = new DateTime(2026, 3, 9, 14, 5, 7, 123, DateTimeKind.Utc);
foreach (var name in new[] { "", "en-US", "ru-RU", "de-DE", "tr-TR", "ja-JP", "ar-SA", "fr-FR" })
{
    var culture = CultureInfo.GetCultureInfo(name);
    Console.WriteLine($"{name}: {1234567.891.ToString("N2", culture)} {(-0.256).ToString("P1", culture)} {1234.5m.ToString("C", culture)} {moment.ToString("D", culture)} {moment.ToString("g", culture)} {"iI".ToUpper(culture)}{"iI".ToLower(culture)} {culture.TextInfo.ListSeparator} {culture.DateTimeFormat.FirstDayOfWeek}");
}
Console.WriteLine(string.Join(' ', new[] { "zebra", "Äpfel", "apfel", "Zebra", "ähre", "öl" }.Order(StringComparer.Create(CultureInfo.GetCultureInfo("de-DE"), false))));
Console.WriteLine(double.Parse("1.234,5", CultureInfo.GetCultureInfo("de-DE")).ToString(CultureInfo.InvariantCulture));

Console.WriteLine("-- format");
Console.WriteLine(FormattableString.Invariant($"{42,8}|{42,-8}|{42:X4}|{42:D6}|{255:x}|{1e10:E3}|{0.1 + 0.2:R}|{1.0 / 3:F4}|{12345.678:#,##0.0}|{-5:+0;-0;zero}|{0:+0;-0;zero}|{true}|{'c'}|{null}"));
Console.WriteLine(FormattableString.Invariant($"{moment:O} {moment:R} {moment:yyyy-MM-dd'T'HH:mm:ss.fff} {TimeSpan.FromSeconds(93784.5):c} {TimeSpan.FromSeconds(-93784.5):g} {new Guid("00112233-4455-6677-8899-aabbccddeeff"):B} {DateOnly.FromDateTime(moment):o} {TimeOnly.FromDateTime(moment):t}"));
Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{2} {0,5:F1} {1:00}", 1.25, 7, "x"));
Console.WriteLine($"{long.MinValue} {ulong.MaxValue} {decimal.MaxValue} {float.Epsilon.ToString(CultureInfo.InvariantCulture)} {double.MaxValue.ToString(CultureInfo.InvariantCulture)} {(-0.0).ToString(CultureInfo.InvariantCulture)} {double.NaN.ToString(CultureInfo.InvariantCulture)}");
Console.WriteLine($"{moment.AddMonths(-1).AddDays(20):yyyy-MM-dd} {(moment - new DateTime(2000, 1, 1)).TotalHours.ToString("F3", CultureInfo.InvariantCulture)} {moment.DayOfYear} {ISOWeek.GetWeekOfYear(moment)} {DateTime.IsLeapYear(2100)} {DateTimeOffset.Parse("2026-01-02T03:04:05+05:30", CultureInfo.InvariantCulture).ToUnixTimeSeconds()}");
foreach (var given in new[] { "12", "-7", " 9 ", "0x1F", "99999999999", "", "1e3", "٣" })
    Console.Write($"{int.TryParse(given, out var n)}:{n} ");
Console.WriteLine();
Console.WriteLine($"{int.Parse("1F", NumberStyles.HexNumber)} {double.Parse("1e-3", CultureInfo.InvariantCulture)} {decimal.Parse("1.10", CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)} {bool.Parse("True")} {Enum.Parse<DayOfWeek>("friday", true)}");

Console.WriteLine("-- builder");
var builder = new StringBuilder("abc");
for (var i = 0; i < 1000; i++)
    builder.Append(i).Append(i % 2 == 0 ? ',' : ';');
builder.Insert(3, "<>").Replace("99", "[]", 0, 500).Remove(10, 5).AppendFormat(CultureInfo.InvariantCulture, "{0:F2}", 1.005).AppendJoin('-', 1, 2, 3).AppendLine();
Console.WriteLine($"{builder.Length} {builder.ToString().Sum(c => c)} {builder[100]} {builder.ToString(0, 40)}");
Console.WriteLine($"{"  trim me\t".Trim()}|{"xxabcxx".Trim('x')}|{"abc".PadLeft(6, '.')}|{"abc".PadRight(6)}|{new string('=', 5)}|{"a-b-c".Split('-', 2)[1]}|{string.Join(null, "abc".Reverse())}|{"abcabc".TrimEnd("bc".ToCharArray())}");
Console.WriteLine($"{"Hello".GetHashCode() == "Hel".Insert(3, "lo").GetHashCode()} {ReferenceEquals(string.Intern("ab" + args.Length), string.Intern("ab0"))} {"a\u0000b".Length} {"\r\nx\ny".ReplaceLineEndings("|")}");

Console.WriteLine("-- regex");
var log = "2026-01-02 ERROR [db] timeout after 30s\n2026-01-03 INFO [web] ok\n2026-01-04 ERROR [web] 500 in 12s";
foreach (var options in new[] { RegexOptions.None, RegexOptions.Compiled, RegexOptions.NonBacktracking })
    Console.WriteLine(string.Join(" / ", Regex.Matches(log, @"^(?<date>\S+) (?<level>[A-Z]+) \[(?<area>\w+)\] .*?(\d+)s$", RegexOptions.Multiline | options).Select(m => $"{m.Groups["date"]} {m.Groups["area"]} {m.Groups[1]} @{m.Index}")));
Console.WriteLine(Regex.Replace(log, @"(\d{4})-(\d\d)-(\d\d)", m => $"{m.Groups[3]}.{m.Groups[2]}.{m.Groups[1]}").Split('\n')[1]);
Console.WriteLine(Regex.Replace("aaa bbb", "(?<=a)a|b(?=b)", "<$0>") + " " + string.Join('|', Regex.Split("a1b22c333d", @"\d+")) + " " + Regex.IsMatch("abcabc", @"^(abc)\1$") + " " + Regex.IsMatch("ПРИВЕТ", "привет", RegexOptions.IgnoreCase));
Console.WriteLine(string.Join(' ', Patterns.Word().Matches("one two-three four_five 6").Select(m => m.Value)) + " " + Patterns.Email().IsMatch("someone@example.org") + Patterns.Email().IsMatch("not an address"));
try
{
    _ = new Regex("(unclosed");
}
catch (RegexParseException error)
{
    Console.WriteLine($"{error.Error} {error.Offset} {error.Message}");
}

internal static partial class Patterns
{
    [GeneratedRegex(@"\b[a-z_]+\b")]
    public static partial Regex Word();

    [GeneratedRegex(@"^[\w.+-]+@[\w-]+\.[\w.]+$", RegexOptions.IgnoreCase)]
    public static partial Regex Email();
}
