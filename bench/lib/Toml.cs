// Чтение repos.toml. Понимает ровно то, что в нём есть: таблицы, строки в одну и несколько строк, встроенную таблицу строк.
using System.Text.RegularExpressions;

internal static class Toml
{
    public static Dictionary<string, Dictionary<string, string>> Read(string path)
    {
        var tables = new Dictionary<string, Dictionary<string, string>>();
        var text = File.ReadAllText(path);
        var table = "";
        var token = new Regex("""\G(?:\s+|#[^\n]*|\[(?<table>[\w.-]+)\]|(?<key>[\w-]+)[ ]*=[ ]*(?:""\"\n?(?<long>.*?)""\"|"(?<text>[^"\\\n]*)"|\{(?<inline>[^}\n]*)\}))""", RegexOptions.Singleline);
        for (var at = 0; at < text.Length;)
        {
            var match = token.Match(text, at);
            if (!match.Success || match.Length == 0)
                throw new Refusal($"{Path.GetFileName(path)}: не разобрано: {text[at..Math.Min(text.Length, at + 60)]}");
            at += match.Length;
            if (match.Groups["table"].Success)
                tables[table = match.Groups["table"].Value] = [];
            else if (match.Groups["inline"].Success)
                tables[$"{table}.{match.Groups["key"].Value}"] = Regex.Matches(match.Groups["inline"].Value, """([\w-]+)\s*=\s*"([^"]*)""").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            else if (match.Groups["key"].Success)
                tables[table][match.Groups["key"].Value] = match.Groups["long"].Success ? match.Groups["long"].Value : match.Groups["text"].Value;
        }
        return tables;
    }
}
