using System.Text;

namespace Sfah.Fuzz;

/// <summary>
/// Код и настройки, у которых в собранные файлы попадает путь: ради них и придуман перенос сборок. <c>{tree0}</c>, <c>{tree1}</c>
/// и <c>{commit}</c> в тексте заменяются при записи настоящим путём этого worktree и коммитом первого: такой путь одинаков во всех worktree.
/// </summary>
internal static class BuildSketch
{
    /// <summary>Имена папок. Длины выбраны так, чтобы путь файла переходил через 128 байтов, а повторённый — через 16384.</summary>
    private static readonly string[] Names =
    [
        "a", "ab", "a/.trees/inner", "ab-", "b", "with space", "длинный путь/ещё", "x.y", "tree+1", "obj/tree", "日本", "é",
        new string('n', 40), new string('m', 41), $"{new string('l', 120)}/{new string('k', 120)}",
    ];

    /// <summary>Папки для worktree. Среди них всегда есть соседи, путь одного из которых — начало пути другого.</summary>
    public static string[] Places(Random random, int count)
    {
        var pair = random.Next(3) switch { 0 => new[] { "a", "ab" }, 1 => ["a", "a/.trees/inner"], _ => ["ab", "ab-"] };
        var others = Names.Except(pair).ToArray();
        random.Shuffle(others);
        string[] chosen = [.. pair, .. others];
        chosen = chosen[..count];
        random.Shuffle(chosen);
        return chosen;
    }

    private static readonly Func<Random, State, string, State>[] Traits =
    [
        (_, state, project) => Property(state, project, "<DebugType>embedded</DebugType>"),
        // Дважды: сжатый PDB зависит от каждого байта, и редкую ошибку видно только на многих разных.
        (_, state, project) => Property(state, project, "<DebugType>embedded</DebugType>"),
        (_, state, project) => Property(state, project, "<EmbedAllSources>true</EmbedAllSources>"),
        (_, state, project) => Property(state, project, "<GenerateDocumentationFile>true</GenerateDocumentationFile><NoWarn>$(NoWarn);CS1591;CS1587</NoWarn>"),
        (random, state, project) => Property(state, project, $"<SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>$(MSBuildThisFileDirectory)../signing.snk</AssemblyOriginatorKeyFile>{(random.Next(3) == 0 ? "<PublicSign>true</PublicSign>" : "")}"),
        (_, state, project) => Property(state, project, "<ContinuousIntegrationBuild>true</ContinuousIntegrationBuild><DeterministicSourcePaths>true</DeterministicSourcePaths>"),
        (random, state, project) => Property(state, project, Pick(random, "<Optimize>true</Optimize>", "<PlatformTarget>x86</PlatformTarget>", "<PlatformTarget>x64</PlatformTarget>", "<ProduceReferenceAssembly>false</ProduceReferenceAssembly>", "<ChecksumAlgorithm>SHA1</ChecksumAlgorithm>", "<DebugType>none</DebugType>", "<FileAlignment>4096</FileAlignment>", "<HighEntropyVA>false</HighEntropyVA>")),
        // Так тестовые проекты запоминают свою папку, например WebApplicationFactory.
        (random, state, project) =>
        {
            var path = Pick(random, "$(MSBuildProjectDirectory)", "$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)/data/файл.txt");
            var value = string.Concat(Enumerable.Repeat(path + Pick(random, "", ":"), Pick(random, 1, 3, 60, 450)));
            return Item(state, project, $"<AssemblyMetadata Include=\"Folder\" Value=\"{value}\" /><AssemblyMetadata Include=\"Project\" Value=\"{project}\" />");
        },
        // Ресурс с путём: написанным автором и созданным при сборке.
        (random, state, project) => random.Next(2) == 0
            ? Item(state, project, "<EmbeddedResource Include=\"place.txt\" />").With(Projects.Folder(project) + "place.txt", "{tree0}/x\n")
            : Item(state, project, "<EmbeddedResource Include=\"obj/place.txt\" />", """<Target Name="WritePlace" BeforeTargets="BeforeBuild"><WriteLinesToFile File="obj/place.txt" Lines="$(MSBuildProjectDirectory)" Overwrite="true" /></Target>"""),
        // Код из obj, который написала цель MSBuild.
        (random, state, project) => Item(state, project, "<Compile Include=\"obj/Place.cs\" />",
            $"""<Target Name="WritePlace2" BeforeTargets="BeforeBuild"><WriteLinesToFile File="obj/Place.cs" Lines="{Code(random, "Placed").Replace("$path$", "$(MSBuildProjectDirectory)", StringComparison.Ordinal).Replace(";", "%3B", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace("\n", "&#10;", StringComparison.Ordinal)}" Overwrite="true" /></Target>"""),
        (random, state, _) => Generator(state, Code(random)),
        (random, state, _) => Generator(state, Code(random) + Code(random, "Second", attribute: false)),
        (random, state, _) => Razor(state, random.Next(1, 12)),
    ];

    public static State Decorate(Random random, State state)
    {
        // PathMap один на всё решение и почти отменяет перенос, поэтому он бывает реже остальных настроек.
        if (random.Next(7) == 0)
            state = Property(state, "Directory.Build.props", $"<PathMap>{Pick(random, "$(MSBuildThisFileDirectory)=/_/", "$(MSBuildProjectDirectory)=/src", "$(MSBuildThisFileDirectory)=./", "$(MSBuildThisFileDirectory)obj=/o,$(MSBuildThisFileDirectory)=/r/")}</PathMap>");
        for (var count = random.Next(3, 8); count > 0; count--)
        {
            state = Pick(random, Traits)(random, state, Choose(random, state));
        }
        for (var count = random.Next(1, 5); count > 0; count--)
            state = Add(random, state, random.Next(1000)).State;
        return Lengths(random, state);
    }

    /// <summary>
    /// Отдельный проект, у которого в атрибутах сборки путь worktree и тексты разной длины. Путь меняет длину, и все блобы записываются заново,
    /// а длина блоба занимает один байт, два или четыре. Ни от кого не зависит, и от него никто, поэтому переносится в каждом наборе настроек.
    /// </summary>
    private static State Lengths(Random random, State state)
    {
        if (!state.Files.TryGetValue("Shop.slnx", out var solution))
            return state;
        // Границы — 128 и 256 байтов, а блоб длиннее своего текста байтов на 13.
        string[] texts = [.. new[] { random.Next(1, 100), random.Next(130, 230), random.Next(260, 1000) }.Select((length, index) => $"<AssemblyMetadata Include=\"Text{index}\" Value=\"{new string('t', length)}\" />")];
        return state.With("Shop.slnx", solution.Replace("</Solution>", "  <Project Path=\"Lengths/Lengths.csproj\" />\n</Solution>", StringComparison.Ordinal))
            .With("Lengths/Lengths.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup><AssemblyMetadata Include=\"Folder\" Value=\"$(MSBuildProjectDirectory)\" />{string.Concat(texts)}</ItemGroup>\n</Project>\n")
            .With("Lengths/Lengths.cs", "public static class Lengths { public static int Get() => 1; }\n");
    }

    /// <summary>Проект, у которого путь попал в саму сборку, в каждом worktree свой, и зависимых уже не перенести. Поэтому чаще берутся те, от кого зависят немногие.</summary>
    private static string Choose(Random random, State state)
    {
        string[] projects = [.. state.Projects.All.Where(project => !project.StartsWith("Web/", StringComparison.Ordinal) && !project.StartsWith("Lengths/", StringComparison.Ordinal))];
        return projects[random.Next(projects.Length)] is var first && random.Next(4) == 0 ? first
            : Pick(random, [.. projects.OrderBy(project => state.Projects.Dependents[project].Length).Take((projects.Length + 1) / 2)]);
    }

    private static T Pick<T>(Random random, params T[] items) => items[random.Next(items.Length)];

    private static State Property(State state, string file, string text) => Append(state, file, $"  <PropertyGroup>{text}</PropertyGroup>\n");

    private static State Item(State state, string file, string text, string target = "") => Append(state, file, $"  <ItemGroup>{text}</ItemGroup>\n{target}");

    private static State Append(State state, string file, string text) => state.With(file, state.Files[file].Replace("</Project>", text + "</Project>", StringComparison.Ordinal));

    /// <summary>Созданный код, в котором путь (<c>$path$</c>) стоит в разных местах.</summary>
    private static string Code(Random random, string name = "Mapped", bool attribute = true)
    {
        var text = new StringBuilder();
        if (attribute && random.Next(3) == 0)
            text.Append($"[assembly: System.Reflection.AssemblyMetadata(\"{name}\", \"{string.Join(':', Enumerable.Repeat("$path$", Pick(random, 1, 2, 3, 3, 450)))}\")]\n");
        text.Append($"namespace Generated {{\npublic static partial class {name} {{\n");
        string[] members =
        [
            "    public static string Whole() => \"$path$\";\n",
            "    public static string Tail() { var first = 1; var text = \"$path$/x\"; System.Func<int, int> next = x => x + first; return text + next(1); }\n",
            "    public static string Twice() { return \"$path$:$path$\" + \"$path$\"; }\n",
            "    public static string Glued(int x) => \"in \" + \"$path$\" + x;\n",
            "    public static string Verbatim() => @\"$path$\";\n",
            "    public static async System.Threading.Tasks.Task<int> Later(int seed)\n    {\n        var before = seed + 1; // $path$\n#line 5 \"$path$/Core.cs\"\n        System.Func<int, int> first = x => x + before;\n#line default\n        await System.Threading.Tasks.Task.Yield();\n#line hidden\n        return first(before);\n#line default\n    }\n",
            "    public static System.Collections.Generic.IEnumerable<string> Each() { yield return \"$path$\"; int kept = 3; yield return \"b\" + kept; }\n",
            "    public static string Caller([System.Runtime.CompilerServices.CallerFilePath] string path = \"\") => path;\n    public static string Here() => Caller();\n",
            "    public static string Local() { string Inner(string x) { var y = x; System.Func<string> z = () => y; return z(); } return Inner(\"$path$\") + Inner(\"b\"); }\n",
        ];
        // Такие места перенос не берёт, и вместе с ними весь файл: их нужно немного.
        string[] refused =
        [
            "    public static readonly string Field = \"$path$\";\n",
            "    public const string Constant = \"$path$\";\n",
            "    public static string Property { get { var x = 5; return \"$path$\" + x; } }\n",
            "    public static string Interpolated(int x) => $\"{x} $path$ {x + 1}\";\n",
            "    public static int Commented(int x) => /* $path$ */ x + 1;\n",
        ];
        if (random.Next(5) == 0)
            text.Append(Pick(random, refused));
        random.Shuffle(members);
        foreach (var member in members.Take(random.Next(1, 5)))
            text.Append(member);
        text.Append("}\n");
        if (random.Next(2) == 0)
            text.Append($"file sealed class Hidden{name} {{ public int Value = 3; }}\npublic static class Use{name} {{ public static int Get() => new Hidden{name}().Value; }}\n");
        return text.Append("}\n").ToString();
    }

    private static State Generator(State state, string code) => !state.Files.ContainsKey("Gen/Gen.csproj") ? state : state.With("Gen/PathGenerator.cs", $$""""
        using System.Linq;
        using Microsoft.CodeAnalysis;

        namespace Gen;

        [Generator]
        public sealed class PathGenerator : IIncrementalGenerator
        {
            public void Initialize(IncrementalGeneratorInitializationContext context) =>
                context.RegisterSourceOutput(context.CompilationProvider, static (output, compilation) =>
                {
                    var path = System.IO.Path.GetDirectoryName(compilation.SyntaxTrees.First(tree => !tree.FilePath.Contains("/obj/")).FilePath);
                    output.AddSource("Paths.g.cs", """
        {{code}}
        """.Replace("$path$", path));
                });
        }

        """");

    /// <summary>Настоящий Razor: номера тегов в созданном коде зависят от длины пути.</summary>
    private static State Razor(State state, int pages)
    {
        if (!state.Files.ContainsKey("Shop.slnx") || state.Files.ContainsKey("Web/Web.csproj"))
            return state;
        state = state.With("Shop.slnx", state.Files["Shop.slnx"].Replace("</Solution>", "  <Project Path=\"Web/Web.csproj\" />\n</Solution>", StringComparison.Ordinal))
            .With("Web/Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n</Project>\n")
            .With("Web/Program.cs", "public static class Program { public static void Main() { } }\n")
            .With("Web/Shared.razor", "@foreach (var item in new[] { 1, 2 })\n{\n    <p @onclick=\"() => _count += item\">@item @_count</p>\n}\n@code { private int _count; }\n")
            .With("Web/Views/_ViewImports.cshtml", "@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers\n@inject IServiceProvider Services\n");
        for (var page = 0; page < pages; page++)
        {
            var forms = string.Concat(Enumerable.Repeat("<form asp-action=\"Save\" class=\"@name\"><a asp-action=\"@name\">@Services.GetHashCode()</a></form>\n", page * 3 + 1));
            state = state.With($"Web/Views/Page{page}.cshtml", $"@{{ var name = \"n\"; Func<int, string> f = x => x + name; }}\n{forms}@f(1)\n@foreach (var c in name) {{ <script src=\"/x.js\" asp-append-version=\"true\"></script> }}\n");
        }
        return state;
    }

    private const string Own = "[System.Runtime.CompilerServices.CallerFilePath] string path = \"\"";

    /// <summary>Файлы автора, которые в каждом worktree одинаковы. Имя типа — <c>$$</c>.</summary>
    private static readonly string[] Files =
    [
        $"public static class $$ {{ static string Am(int i, {Own}) => path; public static string Here() => Am(1) + \"x\" + Am(2); }}\n",
        $"[System.AttributeUsage(System.AttributeTargets.All)]\npublic sealed class $$Attribute({Own}) : System.Attribute {{ public string Path => path; }}\n[$$] public sealed class $$Used {{ [$$] public int Field; [$$] public void Method([$$] int x) {{ }} }}\n",
        "public static class $$ { public static int Get(int x)\n    {\n#line 10 \"{tree0}/grammar.y\"\n        return x + 1;\n#line default\n    } }\n",
        "#line 1 \"{tree1}/Core/$$.cs\"\npublic static class $$ { public static int Get(int x) { var y = x; return y; } }\n",
        "#pragma checksum \"{tree0}/x.cshtml\" \"{ff1816ec-aa5e-4d10-87f7-6f4963833460}\" \"0123456789abcdef0123456789abcdef01234567\"\npublic static class $$ { public static int Get(int x)\n    {\n#line 3 \"{tree0}/x.cshtml\"\n        return x;\n#line default\n    } }\n",
        "public static class $$ { public static int Get(int x)\n    {\n#line 3 \"../../../outside.y\"\n        return x;\n#line 4 \"../../ab/neighbour.y\"\n    } }\n",
        "#warning собрано в {tree0}/x\npublic static class $$ { }\n",
        "public static class $$ { [System.Obsolete(\"{tree0}/x\")] public static void Old() { } public static void Use() => Old(); }\n",
        "public static class $$ { public const string Place = \"{tree0}/Core\"; public static string Get() => \"{tree1}/Core\" + Place.Length; }\n",
        $"public static class $$ {{ static string Am(int i, {Own}) => path; public static string Here() => Am(1); public static string Other() => \"{{tree1}}/Core/$$.cs\"; }}\n",
        $"[System.AttributeUsage(System.AttributeTargets.All)]\npublic sealed class $$Attribute({Own}) : System.Attribute {{ public string Path => path; }}\n[$$] public sealed class $$A;\n[$$(\"{{tree1}}/Core/$$.cs\")] public sealed class $$B;\n[$$(\"{{tree0}}/Core/$$.cs\")] public sealed class $$C;\n",
        "/// <summary>Лежит в {tree0}/Core.</summary>\npublic static class $$ { }\n",
        "public static class $$ { public const string Commit = \"{commit}\"; }\n",
        "[System.ComponentModel.Description(\"{commit}\")] public static class $$ { }\n",
        "public static class $$ { public static System.ReadOnlySpan<byte> Place => \"{tree0}\"u8; static readonly long[] s_table = [1, 2, 3, 4, 5, 6, 7, 8, 9]; public static long At(int i) => s_table[i]; }\n",
        "file sealed class $$Local { public int Value = 7; public sealed class Nested<T> { public T? Item; } }\npublic static class $$ { public static int Get() { var x = new $$Local.Nested<int>(); return new $$Local().Value + x.Item; } }\n",
        "file static class SameName { public static int Value => 1; }\npublic static class $$ { public static int Get() => SameName.Value; }\n",
        "public static class $$ { public static int Get(int x)\n    {\n#line 7 \"../virtual.txt\"\n        int y = x;\n#line (1,1)-(2,5) 3 \"mapped.txt\"\n        y += 2;\n#line default\n        return y;\n    } }\n",
        "public static class $$ { public static async System.Threading.Tasks.Task<int> Get(dynamic d, (int First, string Second) pair) { const string Kept = \"k\"; var (a, b) = pair; foreach (var c in b) { await System.Threading.Tasks.Task.Delay(c); a += c; } System.Func<int> f = () => a + Kept.Length; return f() + (int)d.X; }\n    public static string Kind(string s) => s switch { \"a\" => \"1\", \"b\" => \"2\", \"c\" => \"3\", \"d\" => \"4\", \"e\" => \"5\", \"f\" => \"6\", \"g\" => \"7\", _ => \"\" }; }\n",
        "using Text = System.Text.StringBuilder;\nusing static System.Math;\nnamespace Deep.$$Space { using System.Text.RegularExpressions; public interface I$$ { int Only(); } public enum E$$ { A, B } public static class $$ { public static int Get(Text x) => Max(x.Length, new Regex(\"a\").GetHashCode()); } }\n",
    ];

    /// <summary>Добавляет в случайный проект файл, в котором пути что-то значат.</summary>
    public static (State State, string Note) Add(Random random, State state, int number)
    {
        if (state.Files.ContainsKey("Gen/PathGenerator.cs") && random.Next(4) == 0)
            return (Generator(state, Code(random)), "другой код генератора");
        var project = Choose(random, state);
        // Со всеми исходниками компилятор вкладывает в PDB и файл из #line, а его здесь нет.
        var kinds = Enumerable.Range(0, Files.Length).Where(kind => !Files[kind].Contains("#line", StringComparison.Ordinal) || !state.Files[project].Contains("EmbedAllSources", StringComparison.Ordinal)).ToArray();
        var namesPlace = random.Next(4) == 0;
        // Проект, где автор назвал один из worktree, переносить между ними нельзя, и таких файлов нужно немного.
        var kind = Pick(random, [.. kinds.Where(kind => (Files[kind].Contains("{tree", StringComparison.Ordinal) || Files[kind].Contains("{commit}", StringComparison.Ordinal)) == namesPlace)]);
        // Папка разной глубины и имя, меньшее и большее остальных: от них зависит порядок документов.
        var path = Projects.Folder(project) + Pick(random, "", "", "Папка/", "z z/") + Pick(random, "Extra", "_extra", "Файл") + number + ".cs";
        return (state.With(path, Files[kind].Replace("$$", "Extra" + number, StringComparison.Ordinal)), $"{path}: вид {kind}");
    }

    public static bool IsExtra(string path) => Path.GetFileName(path) is var name && (name.StartsWith("Extra", StringComparison.Ordinal) || name.StartsWith("_extra", StringComparison.Ordinal) || name.StartsWith("Файл", StringComparison.Ordinal));
}
