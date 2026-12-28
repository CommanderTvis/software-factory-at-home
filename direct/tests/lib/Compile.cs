// Из исходников в IL: C# тем же Roslyn, что в SDK, но внутри процесса, IL — опубликованным ilasm. Результат хранится по хешу всего, от чего зависит.
#:include Project.cs

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

/// <summary>Сборка на диске и всё, что ей нужно рядом. Error — почему не собралась.</summary>
internal sealed record Built(string File, Built[] References, string? Error = null)
{
    public string Name => Path.GetFileNameWithoutExtension(File);
    public string Hash => Store.HashFile(File);

    public IEnumerable<Built> All() => References.SelectMany(r => r.All()).Append(this).DistinctBy(b => b.File);
}

internal sealed record CSharpOptions(string Assembly, bool Optimize, string[] Defines, string[] Features, bool Executable = false, bool Private = false, bool Generators = false, bool Pdb = false, string Extra = "");

internal static class Compile
{
    private static readonly Lazy<string[]> s_pack = new(() => Directory.GetFiles(Path.Combine(Store.Pack("Microsoft.NETCore.App.Ref"), "ref/net11.0"), "*.dll"));
    private static readonly ConcurrentDictionary<string, MetadataReference> s_references = new();

    /// <summary>xunit в том виде, в каком его ждут тесты. Сами запускальщики xunit не нужны, только атрибуты и Assert.</summary>
    public static readonly Lazy<Built[]> Xunit = new(() =>
    {
        Built[] packages =
        [
            new(Path.Combine(Store.Package("xunit.abstractions", "2.0.3"), "lib/netstandard2.0/xunit.abstractions.dll"), []),
            new(Path.Combine(Store.Package("xunit.extensibility.core", "2.9.3"), "lib/netstandard1.1/xunit.core.dll"), []),
            new(Path.Combine(Store.Package("xunit.assert", "2.9.3"), "lib/net6.0/xunit.assert.dll"), []),
        ];
        string[] parts = [.. Directory.GetFiles(Path.Combine(Store.Extensions, "Attributes"), "*.cs").Where(f => !f.Contains("OnlyFact") && !f.Contains("OnlyTheory") && !f.Contains("Parallel")), .. "RuntimeConfiguration RuntimeTestModes StaticReflectionConstants TargetFrameworkMonikers TestPlatforms TestRuntimes XunitConstants CoreClrConfigurationDetection".Split(' ').Select(n => Path.Combine(Store.Extensions, n + ".cs"))];
        var extensions = CSharp(parts, packages, new CSharpOptions("Microsoft.DotNet.XUnitExtensions", true, ["NETCOREAPP"], []));
        return extensions.Error is null ? [.. packages, extensions] : throw new Refusal($"Microsoft.DotNet.XUnitExtensions: {extensions.Error}");
    });

    public static MetadataReference Reference(string file, string? alias = null) =>
        alias is null ? s_references.GetOrAdd(file, f => MetadataReference.CreateFromFile(f)) : ((PortableExecutableReference)Reference(file)).WithAliases([alias]);

    public static IEnumerable<MetadataReference> Framework => s_pack.Value.Select(f => Reference(f));

    public static bool IsFramework(string assembly) => s_names.Value.Contains(assembly) || Xunit.Value.Any(x => x.Name == assembly);

    private static readonly Lazy<HashSet<string>> s_names = new(() => [.. s_pack.Value.Select(f => Path.GetFileNameWithoutExtension(f)!)]);

    /// <summary>Хранилище: одинаковые входы дают один и тот же файл, неудача тоже запоминается.</summary>
    private static Built Cached(string key, string assembly, Built[] references, Func<string, string?> make)
    {
        var folder = Store.At($"il/{key}");
        var file = Path.Combine(folder, assembly + ".dll");
        var failed = Path.Combine(folder, "error");
        if (!Directory.Exists(folder))
        {
            var fresh = $"{folder}.{Guid.NewGuid():N}";
            Directory.CreateDirectory(fresh);
            if (make(Path.Combine(fresh, assembly + ".dll")) is { } error)
                File.WriteAllText(Path.Combine(fresh, "error"), error);
            try
            {
                Directory.Move(fresh, folder);
            }
            catch (IOException) when (Directory.Exists(folder))
            {
                Host.Delete(fresh);
            }
        }
        return new Built(file, references, File.Exists(failed) ? File.ReadAllText(failed) : null);
    }

    public static Built CSharp(IReadOnlyList<string> sources, Built[] references, CSharpOptions options, string? generated = null, Func<Built, string?>? alias = null)
    {
        var all = references.SelectMany(r => r.All()).DistinctBy(r => r.File).ToArray();
        if (all.FirstOrDefault(r => r.Error is not null) is { } broken)
            return new Built("", [], $"reference {broken.Name}: {broken.Error}");
        var key = Store.Hash([.. sources.Select(Store.HashFile), "|", .. all.Select(r => r.Hash + alias?.Invoke(r)), "|", options.ToString().Replace("System.String[]", ""), .. options.Defines, "|", .. options.Features, "|", generated ?? "", typeof(CSharpCompilation).Assembly.GetName().Version!.ToString()]);
        return Cached(key, options.Assembly, references, file =>
        {
            var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, options.Defines)
                .WithFeatures(options.Features.Select(f => f.Split('=')).Select(f => KeyValuePair.Create(f[0], f.Length > 1 ? f[1] : "true")));
            // Пути в отладочных данных не должны зависеть от места репозитория: они попадают в стеки.
            var trees = sources.Select(s => CSharpSyntaxTree.ParseText(File.ReadAllText(s), parse, "/_/" + Path.GetFileName(s), System.Text.Encoding.UTF8)).ToList();
            if (generated is not null)
                trees.Add(CSharpSyntaxTree.ParseText(generated, parse, "/_/generated.cs", System.Text.Encoding.UTF8));
            var settings = new CSharpCompilationOptions(options.Executable ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: options.Optimize ? OptimizationLevel.Release : OptimizationLevel.Debug, allowUnsafe: true, warningLevel: 0, generalDiagnosticOption: ReportDiagnostic.Suppress,
                metadataImportOptions: options.Private ? MetadataImportOptions.All : MetadataImportOptions.Public, concurrentBuild: false, deterministic: true);
            if (options.Private)
                IgnoreAccessibility(settings);
            Compilation compilation = CSharpCompilation.Create(options.Assembly, trees, [.. Framework, .. all.Select(r => Reference(r.File, alias?.Invoke(r)))], settings);
            if (options.Generators)
            {
                var driver = CSharpGeneratorDriver.Create(s_generators.Value, parseOptions: parse);
                driver.RunGeneratorsAndUpdateCompilation(compilation, out compilation, out _);
            }
            using var output = File.Create(file);
            using var pdb = options.Pdb ? File.Create(Path.ChangeExtension(file, ".pdb")) : null;
            var result = compilation.Emit(output, pdb, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
            return result.Success ? null : string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(generated is null ? 3 : 1000).Select(d => $"{Path.GetFileName(d.Location.SourceTree?.FilePath)}:{d.Location.GetLineSpan().StartLinePosition.Line + 1} {d.Id} {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}"));
        });
    }

    /// <summary>Тесты лежат и в закрытых классах. ILC доступ не проверяет, остаётся уговорить Roslyn: для этого у него есть только внутренний флаг.</summary>
    private static void IgnoreAccessibility(CSharpCompilationOptions options)
    {
        var flags = typeof(CSharpCompilationOptions).GetProperty("TopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic)!;
        flags.SetValue(options, Enum.Parse(flags.PropertyType, "IgnoreAccessibility"));
    }

    /// <summary>Генераторы самой платформы: LibraryImport, JSON, Regex.</summary>
    private static readonly Lazy<ImmutableArray<ISourceGenerator>> s_generators = new(() =>
        [.. Directory.GetFiles(Path.Combine(Store.Pack("Microsoft.NETCore.App.Ref"), "analyzers/dotnet/cs"), "*.dll").SelectMany(f => new AnalyzerFileReference(f, new Loader()).GetGenerators(LanguageNames.CSharp))]);

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath) { }
        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }

    public static Built Il(IReadOnlyList<string> sources, string assembly, Built[] references)
    {
        var texts = sources.Select(s => Named(File.ReadAllText(s))).ToArray();
        // Имя сборки в тексте бывает чужим, общие правила тестов его подменяют именем проекта.
        var key = Store.Hash([.. texts, assembly, Direct.Version]);
        return Cached(key, assembly, references, file =>
        {
            var folder = Path.GetDirectoryName(file)!;
            var copies = texts.Select((text, i) =>
            {
                var copy = Path.Combine(folder, $"{i}.il");
                File.WriteAllText(copy, text);
                return copy;
            }).ToArray();
            var answer = Probe.Run(Store.Ilasm, ["-QUIET", "-NOLOGO", "-DLL", "-DET", "-OPTIMIZE", $"-ANAME={assembly}", $"-OUTPUT={file}", $"-INCLUDE={Path.GetDirectoryName(sources[0])}", .. copies], Path.GetDirectoryName(sources[0]), seconds: 120);
            return answer.Code == 0 && File.Exists(file) ? null : "ilasm: " + answer.Text.Split('\n').FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase), answer.Text).Trim();
        });
    }

    /// <summary>Тесты ссылаются на библиотеки платформы без версии и ключа. ILC это терпит, а Roslyn такую mscorlib за настоящую не считает.</summary>
    private static string Named(string text) => Regex.Replace(text, @"(\.assembly\s+extern\s+)(?:legacy\s+library\s+)?('?)([\w.]+)\2(\s*)\{([^}]*)\}", match =>
        (match.Groups[3].Value != "mscorlib" && match.Groups[5].Value.Contains("publickeytoken")) || !IsFramework(match.Groups[3].Value) || Xunit.Value.Any(x => x.Name == match.Groups[3].Value) ? match.Value
            : $"{match.Groups[1].Value}{match.Groups[3].Value}{match.Groups[4].Value}{{ .publickeytoken = ({(match.Groups[3].Value is "mscorlib" or "System" ? "B7 7A 5C 56 19 34 E0 89" : "B0 3F 5F 7F 11 D5 0A 3A")}) .ver 4:0:0:0 }}");

    private static readonly ConcurrentDictionary<string, Lazy<Built>> s_projects = new();

    /// <summary>Собирает проект теста и его ссылки. Два одинаковых проекта дают разные файлы, только если у них разные имена.</summary>
    public static Built Project(Project project) => s_projects.GetOrAdd(project.File, _ => new Lazy<Built>(() =>
    {
        if (project.Skip is not null)
            return new Built("", [], project.Skip);
        var references = new List<Built>(Xunit.Value);
        foreach (var (file, alias) in project.References)
        {
            if (!File.Exists(file))
                return new Built("", [], $"no project {Path.GetFileName(file)}");
            if (alias.Length > 0)
                return new Built("", [], "reference with an alias");
            var built = Project(global::Project.Load(file));
            if (built.Error is not null)
                return new Built("", [], $"reference {Path.GetFileName(file)}: {built.Error}");
            references.Add(built);
        }
        if (project["Language"] == "IL")
            return Il(project.Sources, project.Assembly, [.. references]);
        var sources = project.Sources.Concat(HardwareTests.Generate(project)).ToList();
        if (sources.Count == 0)
            return new Built("", [], "no sources");
        // Общие правила тестов дают TestLibrary всем, кто её называет.
        var library = project["TestLibraryProjectPath"];
        if (project.File != library && !references.Any(r => r.Name == "TestLibrary") && sources.Any(s => File.ReadAllText(s).Contains("TestLibrary")))
            references.Add(Project(global::Project.Load(library)));
        // Такой тест сам себе программа: его Main без имени не вызвать из общей.
        project.Whole = sources.Any(s => CSharpSyntaxTree.ParseText(File.ReadAllText(s), new CSharpParseOptions(LanguageVersion.Preview)).GetRoot().ChildNodes().Any(n => n is Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax));
        if (project.Whole)
            sources.Add(Host.At("direct/tests/support/Stress.cs"));
        return CSharp(sources, [.. references], new CSharpOptions(project.Assembly, !project["Optimize"].Equals("false", StringComparison.OrdinalIgnoreCase), project["DefineConstants"].Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            project["Features"].Split(';', StringSplitOptions.RemoveEmptyEntries), Executable: project.Whole, Generators: sources.Any(s => File.ReadAllText(s) is var text && (text.Contains("LibraryImport(") || text.Contains("GeneratedRegex") || text.Contains("JsonSerializable")))));
    })).Value;
}

/// <summary>Тесты HardwareIntrinsics порождает из шаблонов программа, лежащая рядом с ними.</summary>
internal static class HardwareTests
{
    private static readonly ConcurrentDictionary<string, Lazy<MethodInfo>> s_programs = new();

    public static IEnumerable<string> Generate(Project project)
    {
        var parts = project.Name.Split('/');
        if (parts.Length < 4 || parts[1] != "HardwareIntrinsics" || !(parts[2].StartsWith("X86", StringComparison.Ordinal) || parts[2] == "General"))
            return [];
        var set = parts[2] == "General" ? "General" : "X86";
        var name = Path.GetFileNameWithoutExtension(project.File);
        var folder = Store.At($"hwi/{Store.Commit}/{name}");
        var list = Path.Combine(folder, "list.txt");
        var program = s_programs.GetOrAdd(set, _ => new Lazy<MethodInfo>(() =>
        {
            var built = Compile.CSharp([Path.Combine(Store.Tests, $"Common/GenerateHWIntrinsicTests/GenerateHWIntrinsicTests_{set}.cs")], [], new CSharpOptions("generate" + set, true, [], [], Executable: true),
                "global using System; global using System.IO; global using System.Linq; global using System.Collections.Generic;");
            return Assembly.LoadFrom(built.Error is null ? built.File : throw new Refusal(built.Error)).EntryPoint!;
        })).Value;
        lock (program)
        {
            if (!File.Exists(list))
            {
                Host.Delete(folder);
                Directory.CreateDirectory(folder);
                program.Invoke(null, [new[] { name, Path.Combine(Store.Tests, $"JIT/HardwareIntrinsics/{set}/Shared"), folder + "/", list + ".new" }]);
                if (File.Exists(list + ".new"))
                    File.Move(list + ".new", list);
                else
                    File.WriteAllText(list, "");
            }
        }
        return File.ReadLines(list).Where(l => l.Length > 0).Select(l => Path.GetFullPath(l.Trim().Replace('\\', '/'), Path.GetDirectoryName(project.File)!));
    }
}
