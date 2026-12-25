// Разбор командной строки для программ из scripts и packaging. Подключается через #:include вместе с Host.cs.

/// <summary>Параметры вида <c>--имя значение</c>, флаги и остальное. Незнакомое имя — отказ со справкой.</summary>
internal sealed class Options
{
    private readonly List<(string Name, string Value)> named = [];

    public List<string> Rest { get; } = [];

    public Options(IReadOnlyList<string> arguments, string usage, string[]? values = null, string[]? flags = null)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument is "--help" or "-h")
            {
                Console.WriteLine(usage);
                Environment.Exit(0);
            }
            if (!argument.StartsWith("--", StringComparison.Ordinal))
                Rest.Add(argument);
            else if (flags?.Contains(argument) == true)
                named.Add((argument, ""));
            else if (values?.Contains(argument) == true)
                named.Add((argument, i + 1 < arguments.Count ? arguments[++i] : throw new Refusal($"у {argument} нет значения")));
            else
                throw new Refusal($"неизвестный параметр {argument}\n\n{usage}");
        }
    }

    public bool Has(string name) => named.Any(o => o.Name == name);

    /// <summary>Последнее значение параметра. Пустое — то же, что его отсутствие.</summary>
    public string? this[string name] => named.LastOrDefault(o => o.Name == name).Value is { Length: > 0 } value ? value : null;

    public string[] All(string name) => [.. named.Where(o => o.Name == name).Select(o => o.Value)];
}
