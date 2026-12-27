// Синтетическое решение C# заданного размера: одинаковые байты на любой машине, без сети и без чужого кода.
// Проекты слоями: проект i ссылается на несколько прежних. Правки замера — это тот же генератор с меткой круга:
// тело метода, новый публичный метод в корне и новый файл. Метка меняет текст, поэтому кэш на правку не ответит.
using System.Globalization;
using System.Text;

internal static class Generated
{
    /// <summary>Версия генератора: входит в паспорт, и её смена меняет все данные.</summary>
    public const string Version = "generated-csharp-1";

    /// <summary>Размеры, которые мерят: маленькое, среднее и большое решение.</summary>
    public static readonly (string Name, int Projects)[] Sizes = [("small", 10), ("medium", 100), ("large", 300)];

    /// <summary>Создаёт решение в папке. Старые файлы этой папки стираются.</summary>
    public static void Write(string directory, int projects)
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        var solution = new StringBuilder("<Solution>\n");
        for (var i = 0; i < projects; i++)
        {
            var name = Name(i);
            var folder = Path.Combine(directory, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name + ".csproj"), Project(i));
            File.WriteAllText(Path.Combine(folder, "Service.cs"), Source(i, 0, api: false));
            solution.Append($"  <Project Path=\"{name}/{name}.csproj\" />\n");
        }
        solution.Append("</Solution>\n");
        File.WriteAllText(Path.Combine(directory, "Generated.slnx"), solution.ToString());
    }

    /// <summary>Решение, которое собирают команды: файл Generated.slnx.</summary>
    public const string Solution = "Generated.slnx";

    /// <summary>Прежние проекты, от которых зависит проект i: до трёх, по детерминированной формуле.</summary>
    public static int[] DependenciesOf(int i)
    {
        if (i == 0)
            return [];
        var deps = new SortedSet<int> { i - 1 };
        if (i >= 7)
            deps.Add(i / 2);
        if (i >= 13)
            deps.Add(i % 7);
        return [.. deps];
    }

    public static string Name(int i) => $"Lib{i:D4}";

    /// <summary>Файл самого глубокого проекта: правка тела меняет в нём выражение с меткой.</summary>
    public static string BodyFile(int projects) => Path.Combine(Name(projects - 1), "Service.cs");

    /// <summary>Текст файла самого глубокого проекта с меткой тела.</summary>
    public static string BodyText(int projects, int mark) => Source(projects - 1, mark, api: false);

    /// <summary>Файл корня с новым публичным методом: корень нужен всем, поэтому правка дорогая.</summary>
    public static string RootFile => Path.Combine(Name(0), "Service.cs");

    /// <summary>Текст файла корня с новым публичным методом.</summary>
    public static string ApiText(int mark) => Source(0, mark, api: true);

    /// <summary>Новый файл в самом глубоком проекте: другое имя на каждый круг.</summary>
    public static string NewFileName(int projects, int mark) => Path.Combine(Name(projects - 1), $"Extra{mark}.cs");

    /// <summary>Текст нового файла.</summary>
    public static string NewFileText(int projects, int mark) =>
        $"namespace {Name(projects - 1)};\n\npublic static class Extra{mark} {{ public static int Value() => {mark}; }}\n";

    private static string Guid(int i) => $"{{{(0x10000000 + i):X8}-0000-4000-8000-{i:X12}}}";

    private static string Project(int i)
    {
        var refs = string.Concat(DependenciesOf(i).Select(d => $"    <ProjectReference Include=\"..\\{Name(d)}\\{Name(d)}.csproj\" />\n"));
        return $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
            {refs}  </ItemGroup>
            </Project>

            """;
    }

    private static string Source(int i, int mark, bool api)
    {
        var calls = string.Concat(DependenciesOf(i).Select(d => $" + {Name(d)}.Service{d}.Value(x)"));
        var extra = api ? $"\n    public static int Probe{mark}() => {mark};\n" : "";
        return $$"""
            namespace {{Name(i)}};

            public static class Service{{i}}
            {
                public static int Value(int x)
                {
                    var step = x * {{(i % 17) + 2}} + {{mark.ToString(CultureInfo.InvariantCulture)}};
                    return step{{calls}};
                }
            {{extra}}
                public static int Constant => {{i * 3 + 1}};
            }

            """;
    }
}
