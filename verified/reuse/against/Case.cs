// Случайное решение: проекты со ссылками, шаблоны, которые копируются и компилируются, содержимое, которое копируется по цепочке.
using System.Security.Cryptography;
using System.Text;

internal enum Kind { Compile, Reference, Copy }

/// <param name="From">У копии — все источники по порядку: побеждает последний.</param>
internal sealed record Step(Kind Kind, int Project, string[] From, string To);

internal sealed class Case
{
    public string Root { get; }
    public int Projects { get; }
    public string[] Sources { get; }
    public List<Step> Steps { get; } = [];

    /// <summary>По проекту: что он читает.</summary>
    public string[][] Inputs { get; }

    public bool[] HasReference { get; }

    public Case(string root, Random random)
    {
        Root = root;
        Projects = random.Next(1, 6);
        HasReference = [.. Enumerable.Range(0, Projects).Select(_ => random.Next(3) > 0)];
        Inputs = new string[Projects][];
        var sources = new List<string> { "src/shared.cs", "src/doc0.xml", "src/doc1.xml" };
        for (var project = 0; project < Projects; project++)
        {
            var inputs = new List<string> { $"src/{project}/a.cs", $"src/{project}/b.cs" };
            sources.AddRange(inputs);
            if (random.Next(3) == 0)
                inputs.Add("src/shared.cs");
            if (random.Next(4) == 0)
            {
                // Шаблон копируется в obj и компилируется оттуда, иногда через промежуточную копию.
                var (template, made) = ($"src/{project}/template.txt", $"obj/{project}/template.g.cs");
                sources.Add(template);
                if (random.Next(2) == 0)
                {
                    Steps.Add(new(Kind.Copy, project, [template], $"obj/{project}/template.tmp"));
                    template = $"obj/{project}/template.tmp";
                }
                Steps.Add(new(Kind.Copy, project, [template], made));
                inputs.Add(made);
            }
            int[] needed = [.. Enumerable.Range(0, project).Where(_ => random.Next(2) == 0)];
            inputs.AddRange(needed.Select(other => HasReference[other] ? $"obj/{other}/refint/{other}.dll" : $"bin/{other}/{other}.dll"));
            Inputs[project] = [.. inputs];
            Steps.Add(new(Kind.Compile, project, Inputs[project], Assembly(project)));
            if (HasReference[project])
                Steps.Add(new(Kind.Reference, project, [$"obj/{project}/ref/{project}.dll"], $"obj/{project}/refint/{project}.dll"));
            var own = new List<string> { Assembly(project) };
            if (random.Next(6) == 0)
            {
                // Такая же сборка лежит и готовой: пока они равны, запись о порядке копий молчит.
                sources.Add($"src/{project}/prebuilt.dll");
                own.Insert(random.Next(2), $"src/{project}/prebuilt.dll");
            }
            Steps.Add(new(Kind.Copy, project, [.. own], $"bin/{project}/{project}.dll"));
            Steps.AddRange(needed.Select(other => new Step(Kind.Copy, project, [$"bin/{other}/{other}.dll"], $"bin/{project}/{other}.dll")));
            if (random.Next(2) == 0)
            {
                string[] texts = random.Next(4) == 0 ? [$"src/{project}/text.txt", $"src/{project}/other.txt"] : [$"src/{project}/text.txt"];
                sources.AddRange(texts);
                Steps.Add(new(Kind.Copy, project, texts, $"bin/{project}/text.txt"));
                if (project > 0 && random.Next(2) == 0)
                    Steps.Add(new(Kind.Copy, project, [$"bin/{project}/text.txt"], $"bin/{project - 1}/from{project}.txt"));
            }
        }
        Sources = [.. sources];
    }

    public static string Assembly(int project) => $"obj/{project}/{project}.dll";

    public string At(string path) => Path.Combine(Root, path);

    public string? OnDisk(string path) => File.Exists(At(path)) ? File.ReadAllText(At(path)) : null;

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];

    /// <summary>Строка «pub …» попадает в ссылочную сборку, «include …» велит прочесть ещё один файл.</summary>
    public List<(string Path, string Content)> Compile(int project, Func<string, string?> read, out string[] included)
    {
        var (all, open, found) = (new StringBuilder(), new StringBuilder(), new List<string>());
        foreach (var input in Inputs[project])
        {
            var text = read(input) ?? "нет";
            all.Append(input).Append('=').Append(Hash(text)).Append('\n');
            if (input.EndsWith(".dll", StringComparison.Ordinal))
                open.Append(Hash(text)).Append('\n');
            foreach (var line in input.EndsWith(".dll", StringComparison.Ordinal) ? [] : text.Split('\n'))
            {
                if (line.StartsWith("pub ", StringComparison.Ordinal))
                    open.Append(line).Append('\n');
                if (!line.StartsWith("include ", StringComparison.Ordinal))
                    continue;
                found.Add(line[8..]);
                all.Append(line[8..]).Append('=').Append(Hash(read(line[8..]) ?? "нет")).Append('\n');
            }
        }
        included = [.. found.Distinct()];
        return HasReference[project] ? [(Assembly(project), all.ToString()), ($"obj/{project}/ref/{project}.dll", open.ToString())] : [(Assembly(project), all.ToString())];
    }

    /// <summary>Один шаг: что он пишет и что прочёл.</summary>
    public (List<(string Path, string Content)> Written, string[] Read) Run(Step step, Func<string, string?> read)
    {
        if (step.Kind != Kind.Compile)
            return ([(step.To, read(step.From[^1]) ?? "")], step.From);
        var written = Compile(step.Project, read, out var included);
        return (written, [.. step.From.Concat(included).Distinct()]);
    }

    public string[] WrittenBy(Step step) => step.Kind != Kind.Compile ? [step.To] : HasReference[step.Project] ? [Assembly(step.Project), $"obj/{step.Project}/ref/{step.Project}.dll"] : [Assembly(step.Project)];

    /// <summary>Сборка с нуля в памяти: все файлы после неё и что прочёл каждый шаг.</summary>
    public (Dictionary<string, string> Files, string[][] Reads) FromScratch(Dictionary<string, string> sources)
    {
        var files = new Dictionary<string, string>(sources);
        var reads = new List<string[]>();
        foreach (var step in Steps)
        {
            var (written, read) = Run(step, path => files.GetValueOrDefault(path));
            reads.Add(read);
            foreach (var (path, content) in written)
                files[path] = content;
        }
        return (files, [.. reads]);
    }
}
