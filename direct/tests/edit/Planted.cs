// Намеренные ошибки постоянного компилятора: проверка обязана заметить каждую. Портится копия direct/compiler, исходники не трогаются.
// Подключается через #:include после Direct.cs.

/// <param name="Edits">Правки, на которых ошибка обязана проявиться; начинать с первой и возвращаться к ней.</param>
internal sealed record Bug(string Name, string File, string From, string To, string[] Edits)
{
    /// <summary>Ошибка видна только в программе с номерами строк.</summary>
    public bool Lines { get; init; }
}

internal static class Planted
{
    public static readonly Bug[] All =
    [
        new("callers that inlined the method keep the old code", "Resident/Session/ResidentSession.cs",
            "else if (_compilation.Graph.IsMarkedHere(node))\n                    compiled.Add(node);",
            "else if (_compilation.Graph.IsMarkedHere(node))\n                {\n                    if (node is not IResidentMethodNode caller || caller.Method.GetTypicalMethodDefinition() == method)\n                        compiled.Add(node);\n                }",
            ["small method, inlined into its caller"]),
        new("the table of strings stays old", "Resident/Session/ResidentSession.cs",
            "foreach (ArrayOfFrozenObjectsNode node in _frozen)", "foreach (ArrayOfFrozenObjectsNode node in _frozen.Take(0))", ["text"]),
        new("the identity of the assembly stays old", "Resident/Session/ResidentSession.cs",
            "foreach ((byte[] before, byte[] after) in identities)", "foreach ((byte[] before, byte[] after) in identities.Take(0))", ["large method"]),
        new("the answer that a method never returns is kept", "Jit/Importer.Calls.cs", "bool keep = ", "bool keep = true || ", ["helper that never returned now returns"]),
        new("removed strings stay in the program", "Resident/Graph/ParallelDependencyAnalyzer.Record.cs",
            "if (!_isMarked[number] || marked[number])", "if (true)", ["text"]),
        new("line numbers stay old", "Resident/Session/ResidentSession.cs",
            "foreach (ObjectNode node in _lines)", "foreach (ObjectNode node in _lines.Take(0))", ["line above a throw"]) { Lines = true },
        new("a method whose lines only moved keeps the old ones", "Resident/Session/ResidentSession.cs",
            "                _compilation.RefreshDebugInfo(node);\n", "", ["comment moves lines of a method with a removed branch"]) { Lines = true },
    ];

    /// <summary>Собирает компилятор с ошибкой, под JIT. Возвращает его папку.</summary>
    public static string Build(Bug bug)
    {
        var code = Host.At("artifacts/direct/planted/compiler");
        Host.Delete(code);
        Host.Copy(Host.At("direct/compiler"), code);
        var file = Path.Combine(code, bug.File);
        var text = File.ReadAllText(file);
        if (text.Split(bug.From).Length != 2)
            throw new Refusal($"{bug.File}: место для ошибки «{bug.Name}» изменилось");
        File.WriteAllText(file, text.Replace(bug.From, bug.To));
        return Direct.BuildVariant(code, "planted");
    }
}
