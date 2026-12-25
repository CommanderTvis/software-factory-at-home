using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Fuzz;

/// <summary>
/// Черновая компиляция внутри фаззера, без MSBuild, пакетов и генераторов. Судить о sfah по ней нельзя. Она нужна при
/// сжатии: за миллисекунды отсеивает кандидатов, в которых код сломался посторонним образом.
/// </summary>
internal sealed class Sketch(string? sdk)
{
    private const string Usings = """
        global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq;
        global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;
        """;

    private readonly ConcurrentDictionary<string, Lazy<(CSharpCompilation Compilation, View View)>> known = new(StringComparer.Ordinal);
    private readonly Lazy<ImmutableArray<MetadataReference>> framework = new(() => Framework(sdk));

    /// <param name="Errors">Ошибки без координат: при сжатии строки сдвигаются.</param>
    /// <param name="Ids">Коды всех диагностик.</param>
    /// <param name="Places">Код и строка каждой диагностики: у застрявшей в кэше отличается только место.</param>
    internal sealed record View(HashSet<string> Errors, HashSet<string> Ids, HashSet<string> Places)
    {
        public View()
            : this(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal))
        {
        }
    }

    public View Of(State state)
    {
        var projects = state.Projects;
        var settings = string.Concat(state.Files.Where(f => f.Key.EndsWith("Directory.Build.props", StringComparison.Ordinal)).Select(f => f.Value));
        var done = new Dictionary<string, (string Key, CSharpCompilation Compilation)>(StringComparer.Ordinal);
        var view = new View();
        foreach (var project in projects.All.OrderBy(p => projects.Dependencies(p).Count))
        {
            var own = settings + state.Files[project];
            string[] sources = [.. state.Sources.Where(path => projects.Owner(path) == project)];
            (string Key, CSharpCompilation Compilation)[] dependencies = [.. projects.Dependencies(project).Where(done.ContainsKey).Order(StringComparer.Ordinal).Select(p => done[p])];
            // Кандидаты отличаются мелочами, поэтому нетронутый проект берётся готовым.
            var key = State.Digest([project, own, .. sources.SelectMany(path => new[] { path, state.Files[path] }), "|", .. dependencies.Select(d => d.Key)]);
            var (compilation, part) = known.GetOrAdd(key, _ => new(() => Compile(project, own, sources.Select(path => state.Files[path]), dependencies.Select(d => d.Compilation)))).Value;
            done[project] = (key, compilation);
            view.Errors.UnionWith(part.Errors);
            view.Ids.UnionWith(part.Ids);
            view.Places.UnionWith(part.Places);
        }
        return view;
    }

    private (CSharpCompilation, View) Compile(string project, string settings, IEnumerable<string> sources, IEnumerable<CSharpCompilation> dependencies)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Diagnose, preprocessorSymbols: ["DEBUG", "TRACE"]);
        var trees = sources.Select(text => CSharpSyntaxTree.ParseText(text, parse)).ToList();
        if (settings.Contains("<ImplicitUsings>enable", StringComparison.Ordinal))
            trees.Add(CSharpSyntaxTree.ParseText(Usings, parse));
        var options = new CSharpCompilationOptions(
            settings.Contains("<OutputType>Exe", StringComparison.Ordinal) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: settings.Contains("<Nullable>enable", StringComparison.Ordinal) ? NullableContextOptions.Enable : NullableContextOptions.Disable,
            warningLevel: 9999);
        var compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(project), trees, framework.Value.AddRange(dependencies.Select(d => d.ToMetadataReference())), options);
        var view = new View();
        foreach (var diagnostic in compilation.GetDiagnostics())
        {
            view.Ids.Add(diagnostic.Id);
            view.Places.Add($"{diagnostic.Id} {project} {diagnostic.Location.GetLineSpan().StartLinePosition}");
            if (diagnostic.Severity == DiagnosticSeverity.Error)
                view.Errors.Add(diagnostic.Id + diagnostic.GetMessage());
        }
        return (compilation, view);
    }

    private static ImmutableArray<MetadataReference> Framework(string? sdk)
    {
        // <dotnet>/shared/Microsoft.NETCore.App/<версия>/System.Private.CoreLib.dll
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var packs = Path.GetFullPath(Path.Combine(runtime, "../../../packs/Microsoft.NETCore.App.Ref"));
        var major = (sdk ?? Path.GetFileName(runtime)).Split('.')[0];
        var pack = Directory.Exists(packs) ? Directory.GetDirectories(packs, major + ".*").Order(StringComparer.Ordinal).LastOrDefault() : null;
        var folder = pack is null ? runtime : Path.Combine(pack, "ref", $"net{major}.0");
        return [.. Directory.GetFiles(folder, "*.dll").Where(IsManaged).Select(path => MetadataReference.CreateFromFile(path))];

        static bool IsManaged(string path)
        {
            using var file = File.OpenRead(path);
            using var reader = new System.Reflection.PortableExecutable.PEReader(file);
            return reader.HasMetadata;
        }
    }
}
