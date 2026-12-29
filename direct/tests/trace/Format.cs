// Ключи записей SFAH_DIRECT_TRACE: что описано в direct/README.md (блок ```fields) и что встретилось в файлах.
#:include ../../../scripts/lib/Host.cs

using System.Text.Json;
using System.Text.RegularExpressions;

internal static class TraceFormat
{
    private static readonly Lazy<(string[] Keys, string Text)> s_readme = new(() =>
    {
        string readme = File.ReadAllText(Host.At("direct/README.md")).ReplaceLineEndings("\n");
        Match section = Regex.Match(readme, "^## Trace of one method\n(.*?)(?=^## |\\z)", RegexOptions.Multiline | RegexOptions.Singleline);
        Match fields = Regex.Match(section.Groups[1].Value, "^```fields\n(.*?)^```\n", RegexOptions.Multiline | RegexOptions.Singleline);
        if (!fields.Success)
            throw new Refusal("в direct/README.md нет блока ```fields в разделе о записях");
        var keys = new List<string>();
        foreach (string line in fields.Groups[1].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            keys.AddRange(parts.Skip(1).Select(key => parts[0] == "." ? key : parts[0] + "." + key));
        }
        return ([.. keys], section.Groups[1].Value.Remove(fields.Index, fields.Length));
    });

    /// <summary>Пути ключей из блока fields: «allocation.ins.uses.value».</summary>
    public static IReadOnlyList<string> Described() => s_readme.Value.Keys;

    public static void Walk(JsonElement value, string path, HashSet<string> into)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
                Walk(item, path, into);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in value.EnumerateObject())
            {
                string inner = path.Length == 0 ? property.Name : path + "." + property.Name;
                into.Add(inner);
                Walk(property.Value, inner, into);
            }
        }
    }

    /// <summary>Встретившийся ключ должен быть в блоке fields, а каждый ключ блока — назван в тексте раздела.</summary>
    public static IEnumerable<string> Wrong(IReadOnlyCollection<string> found)
    {
        var (keys, text) = s_readme.Value;
        var known = keys.ToHashSet();
        foreach (string path in found.Where(path => !known.Contains(path)).Order(StringComparer.Ordinal))
            yield return "ключ не описан: " + path;
        var named = Regex.Matches(text, "`([^`\n]+)`").SelectMany(m => Regex.Matches(m.Groups[1].Value, "[A-Za-z][A-Za-z0-9]*").Select(word => word.Value)).ToHashSet();
        foreach (string path in keys.Where(path => !named.Contains(path[(path.LastIndexOf('.') + 1)..])))
            yield return "ключ есть в блоке fields, но не объяснён в тексте: " + path;
    }
}
