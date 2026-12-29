// Обычные правки в настоящих программах, от тела метода до поля в типе, которым пользуются все. Их сверяет objects-check и меряет objects-measure.

internal static class Daily
{
    private const string Statistics = "ViewModels/Statistics.cs";

    public static Edit[] Edits(Subject subject) => subject.Name switch
    {
        "hello" =>
        [
            Same(subject), Body(subject),
            new("new method", "Program.cs", "Console.WriteLine(\"Hello, World!\");", "Console.WriteLine(Text());\nstatic string Text() => \"Hello, World!\";"),
            new("new type", "Program.cs", "Console.WriteLine(\"Hello, World!\");", "Console.WriteLine(new Greeting(\"World\"));\n\ninternal sealed record Greeting(string Name);"),
            new("new framework call", "Program.cs", "Console.WriteLine(\"Hello, World!\");", "Console.WriteLine(\"Hello, World!\" + System.Numerics.BigInteger.Pow(7, args.Length));"),
        ],
        "api" =>
        [
            Same(subject), Body(subject),
            new Edit("new method", "Program.cs", "app.Run();", "app.Run();\n\nstatic bool Known(Todo todo) => todo.Title != null;").And("a => a.Id == id", "a => a.Id == id && Known(a)"),
            new Edit("new type", "Program.cs", "public record Todo(", "public class Extra { public int Count { get; set; } public override string ToString() => $\"{Count}\"; }\n\npublic record Todo(").And("app.Run();", "app.Logger.LogInformation(\"{extra}\", new Extra());\napp.Run();"),
            new("new lambda", "Program.cs", "() => sampleTodos)", "() => sampleTodos.Where(todo => todo.Id > 0).ToArray())"),
            new("new endpoint", "Program.cs", "app.Run();", "todosApi.MapGet(\"/count\", () => sampleTodos.Length);\n\napp.Run();"),
            new("new framework call", "Program.cs", "app.Run();", "app.Logger.LogInformation(\"{hash}\", System.Security.Cryptography.SHA256.HashData([1, 2]).Length);\napp.Run();"),
            new("new property of a serialized type", "Program.cs", "bool IsComplete = false)", "bool IsComplete = false, int Weight = 0)"),
        ],
        "sourcegit" =>
        [
            Same(subject), Body(subject),
            new Edit("new method", Statistics, "        private void LoadBranches()", "        private bool Ready() => SelectedReport != null;\n\n        private void LoadBranches()").And("SelectedReport == null ||", "!Ready() ||"),
            new Edit("new type", Statistics, "    public class Statistics : ObservableObject", "    public class Extra { public int Count(List<string> x) => x.Count + 1; }\n\n    public class Statistics : ObservableObject").And("            _repo = repo;", "            _repo = repo + new string(' ', new Extra().Count([]) - 1);"),
            new("new lambda", Statistics, "branches.Insert(0, _selectedBranch);", "branches.RemoveAll(branch => branch.Name == null);\n                branches.Insert(0, _selectedBranch);"),
            new("new framework call", Statistics, "branches.Insert(0, _selectedBranch);", "branches.Insert(System.Numerics.BigInteger.Pow(0, 3).IsZero ? 0 : 1, _selectedBranch);"),
            new("new field in a type used everywhere", "Models/Branch.cs", "        public string Name { get; set; }", "        public int Extra { get; set; }\n        public string Name { get; set; }"),
        ],
        _ => throw new Refusal($"нет правок для {subject.Name}"),
    };

    private static Edit Same(Subject subject) => new("nothing", subject.Edited, "", "");

    private static Edit Body(Subject subject) => new("method body", subject.Edited, subject.From, subject.To);
}
