// Тесты из src/tests: какие проекты берём, как они складываются в программы по несколько сотен тестов и Main для каждой.
#:include Compile.cs

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>Программа, собранная в IL. Main — её главная сборка, References — остальные. Tests пуст у программ с собственным Main.</summary>
internal sealed record TestProgram(string Name, string Main, string[] References, string[] Tests, string[] IlcArguments);

/// <summary>Что вышло из дерева тестов. Skipped: проект и причина.</summary>
internal sealed record Suite(TestProgram[] Programs, Dictionary<string, string> Skipped)
{
    /// <summary>Папка в src/tests, имя программ из неё и дополнительные аргументы ILC.</summary>
    private static readonly (string Folder, string Name, string[] Arguments)[] s_areas =
    [
        ("JIT/CodeGenBringUpTests", "bringup", []),
        ("JIT/Directed", "directed", []),
        ("JIT/Generics", "generics", []),
        ("JIT/HardwareIntrinsics/General", "hwi-general", []),
        ("JIT/HardwareIntrinsics", "hwi-x86", ["--instruction-set:x86-64-v3"]),
        ("JIT/IL_Conformance", "il", []),
        ("JIT/Intrinsics", "intrinsics", []),
        ("JIT/Math", "intrinsics", []),
        ("JIT/Methodical", "methodical", []),
        ("JIT/Performance", "performance", []),
        ("JIT/PGO", "misc", []),
        ("JIT/Regression", "regression", []),
        ("JIT/SIMD", "simd", []),
        ("JIT/jit64", "jit64", []),
        ("JIT/opt", "opt", []),
        ("JIT", "misc", []),
        ("Loader", "loader", []),
        ("GC", "gc", []),
        ("async", "async", []),
        ("baseservices", "baseservices", []),
        ("Exceptions", "baseservices", []),
        ("CoreMangLib", "misc", []),
        ("Regressions", "misc", []),
        ("reflection", "misc", []),
        ("Interop", "interop", []),
        ("nativeaot", "nativeaot", []),
    ];

    /// <summary>Больше тестов в программе — меньше сборок эталона, но дороже повтор после падения.</summary>
    private const int Limit = 400;

    /// <summary>Собирает всё, что собирается. Итог хранится: он зависит только от коммита и этого кода.</summary>
    public static Suite Load()
    {
        var key = Store.Hash([Store.Commit, .. "Store Project Compile Suite".Split(' ').Select(n => Store.HashFile(Host.At($"direct/tests/lib/{n}.cs"))), .. Support.Select(Store.HashFile), Store.HashFile(Breakers)]);
        var file = Store.At($"suite/{key}.json");
        if (File.Exists(file))
            return JsonSerializer.Deserialize<Suite>(File.ReadAllText(file), s_json)!;
        Store.FetchTests();
        Console.WriteLine("собираю тесты runtime в IL, один раз на коммит");
        var suite = Make();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(suite, s_json));
        return suite;
    }

    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    public static readonly string[] Support = [Host.At("direct/tests/support/Stress.cs"), Host.At("direct/tests/support/Runner.cs")];

    /// <summary>Проекты, на которых падает сам опубликованный ILC или линкер: их нельзя класть в общую программу.</summary>
    public static string Breakers => Host.At("direct/tests/breakers.tsv");

    private static Suite Make()
    {
        var skipped = new ConcurrentDictionary<string, string>();
        foreach (var line in File.ReadLines(Breakers).Where(l => l.Length > 0 && l[0] != '#'))
            skipped[line.Split('\t')[0]] = line.Split('\t')[1];
        var files = Directory.EnumerateFiles(Store.Tests, "*.*proj", SearchOption.AllDirectories).Where(f => f.EndsWith(".csproj") || f.EndsWith(".ilproj") || f.EndsWith(".fsproj")).Order(StringComparer.Ordinal)
            .Select(f => (File: f, Name: Path.GetRelativePath(Store.Tests, f))).Where(p => s_areas.Any(a => p.Name.StartsWith(a.Folder + "/", StringComparison.Ordinal))).ToArray();
        var whole = new ConcurrentBag<TestProgram>();
        var ready = new (Built Built, string[] Calls, string[] Names)?[files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
        {
            var (file, name) = files[i];
            if (skipped.ContainsKey(name))
                return;
            if (Refuse(file, out var project) is { } reason)
            {
                skipped[name] = reason;
                return;
            }
            var built = Compile.Project(project!);
            if (built.Error is not null)
            {
                skipped[name] = "does not compile: " + built.Error;
                return;
            }
            if (project!.Whole)
            {
                whole.Add(new TestProgram("whole-" + project.Assembly.ToLowerInvariant(), built.File, [.. built.References.SelectMany(r => r.All()).Select(r => r.File).Distinct()], [], []));
                return;
            }
            var (calls, names, why) = Calls.Find(built, project!["CLRTestExecutionArguments"]);
            if (calls.Length == 0)
                skipped[name] = why ?? "no tests";
            else
                ready[i] = (built, calls, names);
        });
        // Один исходник собирают в четырёх видах: с отладкой и без, с оптимизацией и без. Одинаковый IL повторять незачем.
        var programs = new List<TestProgram>();
        var seen = new HashSet<string>();
        foreach (var area in s_areas.Select((a, i) => (Area: a, Index: i)).GroupBy(a => a.Area.Name))
        {
            var bins = new List<List<int>>();
            for (var i = 0; i < files.Length; i++)
            {
                if (ready[i] is not { } item || s_areas.First(a => files[i].Name.StartsWith(a.Folder + "/", StringComparison.Ordinal)).Name != area.Key)
                    continue;
                if (!seen.Add(Likeness(files[i].File)))
                {
                    skipped[files[i].Name] = "same IL as another project";
                    continue;
                }
                // В одной программе не может быть двух разных сборок с одним именем.
                var bin = bins.FirstOrDefault(b => b.Sum(j => ready[j]!.Value.Calls.Length) + item.Calls.Length <= Limit && !Clash(b.SelectMany(j => ready[j]!.Value.Built.All()), item.Built.All()));
                if (bin is null)
                    bins.Add(bin = []);
                bin.Add(i);
            }
            programs.AddRange(bins.AsParallel().AsOrdered().Select((bin, index) => Merge($"{area.Key}-{index + 1:00}", [.. bin.Select(i => (files[i].Name, ready[i]!.Value.Built, ready[i]!.Value.Calls, ready[i]!.Value.Names))], area.First().Area.Arguments, skipped)));
        }
        return new Suite([.. programs, .. whole.OrderBy(p => p.Name, StringComparer.Ordinal)], new Dictionary<string, string>(skipped.OrderBy(p => p.Key, StringComparer.Ordinal)));
    }

    private static bool Clash(IEnumerable<Built> left, IEnumerable<Built> right)
    {
        var names = left.DistinctBy(b => b.File).ToDictionary(b => b.Name, b => b.File, StringComparer.OrdinalIgnoreCase);
        return right.Any(b => names.TryGetValue(b.Name, out var file) && file != b.File);
    }

    private static string Likeness(string file)
    {
        var project = Project.Load(file);
        return Store.Hash([.. project.Sources.Select(Store.HashFile), project["Language"] == "IL" ? "" : project["Optimize"].ToLowerInvariant() + project["DefineConstants"] + project["Features"], .. project.Name.Contains("HardwareIntrinsics") ? [project.Name] : Array.Empty<string>(), project["CLRTestExecutionArguments"]]);
    }

    private static string? Refuse(string file, out Project? project)
    {
        project = null;
        if (file.EndsWith(".fsproj", StringComparison.Ordinal))
            return "F#";
        project = Project.Load(file);
        if (project.Skip is not null)
            return project.Skip;
        if (project.Is("NativeAotIncompatible"))
            return "marked NativeAotIncompatible";
        if (project.Is("CLRTestTargetUnsupported") || project.Is("DisableProjectBuild"))
            return "not for linux-x64";
        if (project.Is("IsLongRunningGCTest") || project.Is("IsGCSimulatorTest"))
            return "long GC test";
        if (project.Native.Count > 0)
            return "needs a native library";
        if (project["CLRTestKind"] is "SharedLibrary" or "BuildOnly" || project["OutputType"] == "Library")
            return "library of other tests";
        if (project.Sources.Count == 0 && !project.Name.Contains("HardwareIntrinsics"))
            return "no sources: a runner of other projects";
        return null;
    }

    private static TestProgram Merge(string name, (string Project, Built Built, string[] Calls, string[] Names)[] parts, string[] arguments, ConcurrentDictionary<string, string> skipped)
    {
        var text = new StringBuilder();
        // Номер строки в порождённом тексте — номер проекта: по нему находится тест, который нельзя вызвать.
        var owners = new Dictionary<int, int>();
        for (var i = 0; i < parts.Length; i++)
            text.AppendLine($"extern alias t{i};");
        var hasLibrary = parts.Any(p => p.Built.All().Any(b => b.Name == "TestLibrary"));
        if (hasLibrary)
            text.AppendLine("extern alias testlib;");
        if (parts.Any(p => p.Built.All().Any(b => b != p.Built && b.Name != "TestLibrary" && !Compile.Xunit.Value.Contains(b))))
            text.AppendLine("extern alias other;");
        text.AppendLine("internal static class SfahTests\n{\n    private static int Main() => SfahRunner.Run(s_tests.Length, i => s_tests[i], Reseed);");
        // Случайные данные тестов иначе были бы разными в каждом запуске.
        text.AppendLine($"    private static void Reseed() {{ {(hasLibrary ? "testlib::TestLibrary.Generator.m_rand = new System.Random(20010415);" : "")} }}");
        text.AppendLine("    private static readonly System.Action[] s_tests =\n    [");
        for (var i = 0; i < parts.Length; i++)
            foreach (var call in parts[i].Calls)
            {
                owners[text.ToString().Count(c => c == '\n') + 1] = i;
                text.AppendLine($"        () => {{ {call.Replace("$ALIAS$", $"t{i}")} }},");
            }
        text.AppendLine("    ];\n}");
        var aliases = parts.Select((p, i) => (p.Built.File, Alias: $"t{i}")).ToDictionary(p => p.File, p => p.Alias);
        var built = Compile.CSharp(Support, [.. parts.Select(p => p.Built)], new CSharpOptions("app", true, [], [], Executable: true, Private: true, Extra: "runner"), text.ToString(),
            b => aliases.TryGetValue(b.File, out var alias) ? alias : b.Name == "TestLibrary" ? "testlib" : Compile.Xunit.Value.Any(x => x.File == b.File) ? null : "other");
        if (built.Error is not null)
        {
            var bad = new Dictionary<int, string>();
            foreach (var error in built.Error.Split("; "))
                if (Regex.Match(error, @"^generated\.cs:(\d+) (.*)") is { Success: true } match && owners.TryGetValue(int.Parse(match.Groups[1].Value), out var owner))
                    bad.TryAdd(owner, match.Groups[2].Value);
            if (bad.Count == 0)
            {
                File.WriteAllText(Store.At($"{name}.failed.cs"), text.ToString());
                throw new Refusal($"{name}: {built.Error}");
            }
            foreach (var (owner, error) in bad)
                skipped[parts[owner].Project] = "cannot be called from C#: " + error;
            return Merge(name, [.. parts.Where((_, i) => !bad.ContainsKey(i))], arguments, skipped);
        }
        return new TestProgram(name, built.File, [.. built.References.SelectMany(r => r.All()).Select(r => r.File).Distinct()], [.. parts.SelectMany(p => p.Names.Select(n => $"{p.Project}: {n}"))], arguments);
    }
}

/// <summary>Находит в собранном тесте методы [Fact], [Theory] или Main и пишет для каждого вызов на C#.</summary>
internal sealed class Calls(IAssemblySymbol self)
{
    private static readonly SymbolDisplayFormat s_full = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public static (string[] Calls, string[] Names, string? Why) Find(Built built, string arguments)
    {
        var all = built.All().ToArray();
        var reference = Compile.Reference(built.File);
        var compilation = CSharpCompilation.Create("find", [], [.. Compile.Framework, .. all.Select(b => Compile.Reference(b.File))], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All));
        var assembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!;
        var calls = new List<string>();
        var names = new List<string>();
        string? why = null;
        var methods = Types(assembly.GlobalNamespace).SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()).ToArray();
        foreach (var method in methods.Where(m => m.GetAttributes().Any(IsTest)))
        {
            try
            {
                foreach (var (call, suffix) in new Calls(assembly).Write(method))
                {
                    calls.Add(call);
                    names.Add(method.ContainingType.ToDisplayString() + "." + method.Name + suffix);
                }
            }
            catch (NotSupportedException error)
            {
                why = error.Message;
            }
        }
        if (calls.Count == 0 && why is null && methods.Where(m => m is { Name: "Main", IsStatic: true, Arity: 0 } && m.ContainingType.Arity == 0).ToArray() is [var main])
        {
            var array = "new string[] { " + string.Join(", ", arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(a => SymbolDisplay.FormatLiteral(a.Trim('"'), true))) + " }";
            if (main.Parameters.Length > 1 || !Speakable(main.ContainingType))
                why = "name that C# cannot say";
            else
            {
                calls.Add(Result(main, $"{new Calls(assembly).Name(main.ContainingType)}.Main({(main.Parameters.Length == 1 ? array : "")})"));
                names.Add(main.ContainingType.ToDisplayString() + ".Main");
            }
        }
        return ([.. calls], [.. names], why);
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol from) =>
        from.GetMembers().SelectMany(m => m switch { INamespaceSymbol n => Types(n), INamedTypeSymbol t => Types(t).Prepend(t), _ => [] });

    private static bool IsTest(AttributeData attribute) => attribute.AttributeClass?.Name is "FactAttribute" or "TheoryAttribute" or "ConditionalFactAttribute" or "ConditionalTheoryAttribute" or "LinuxOnlyFactAttribute" or "UnixOnlyFactAttribute";

    private static bool Speakable(ITypeSymbol type) => Parts(type).All(SyntaxFacts.IsValidIdentifier);

    private static IEnumerable<string> Parts(ISymbol? symbol) => symbol is null or INamespaceSymbol { IsGlobalNamespace: true } ? [] : Parts(symbol.ContainingSymbol is IModuleSymbol or IAssemblySymbol ? null : symbol.ContainingSymbol).Append(symbol.Name);

    /// <summary>Имя типа для C#: у каждой сборки в общей программе свой псевдоним.</summary>
    private string Name(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => $"{Name(array.ElementType)}[{new string(',', array.Rank - 1)}]",
        IPointerTypeSymbol pointer => Name(pointer.PointedAtType) + "*",
        INamedTypeSymbol { IsTupleType: true } => type.ToDisplayString(s_full),
        INamedTypeSymbol { Arity: > 0 } generic => $"{(generic.ContainingType is { } outer ? Name(outer) + "." : Prefix(type) + Space(type))}{type.Name}<{string.Join(", ", generic.TypeArguments.Select(Name))}>",
        { SpecialType: not SpecialType.None } => type.ToDisplayString(s_full),
        _ => type.ToDisplayString(s_full).Replace("global::", Prefix(type)),
    };

    private string Prefix(ITypeSymbol type) =>
        SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, self) ? "$ALIAS$::" : type.ContainingAssembly?.Name is not { } name || Compile.IsFramework(name) ? "global::" : name == "TestLibrary" ? "testlib::" : "other::";

    private static string Space(ITypeSymbol type) => type.ContainingNamespace is { IsGlobalNamespace: false } space ? space.ToDisplayString() + "." : "";

    private IEnumerable<(string Call, string Suffix)> Write(IMethodSymbol method)
    {
        var type = method.ContainingType;
        if (method.IsGenericMethod || type.IsGenericType || (type.ContainingType?.IsGenericType ?? false))
            throw new NotSupportedException("generic test");
        if (!Speakable(type) || !SyntaxFacts.IsValidIdentifier(method.Name))
            throw new NotSupportedException("name that C# cannot say");
        if (type.AllInterfaces.Any(i => i.Name == "IClassFixture"))
            throw new NotSupportedException("class fixture");
        if (!method.IsStatic && (type.IsAbstract || (type.IsReferenceType && !type.InstanceConstructors.Any(c => c.Parameters.Length == 0))))
            throw new NotSupportedException("no way to create the test class");
        var disposable = type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable);
        string Call(string arguments) => method.IsStatic ? Result(method, $"{Name(type)}.@{method.Name}({arguments})")
            : disposable ? $"using (var test = new {Name(type)}()) {{ {Result(method, $"test.@{method.Name}({arguments})")} }}" : Result(method, $"new {Name(type)}().@{method.Name}({arguments})");
        var skip = Skip(method);
        if (method.Parameters.Length == 0)
        {
            yield return (skip + Call(""), "");
            yield break;
        }
        var found = false;
        foreach (var data in method.GetAttributes())
        {
            if (data.AttributeClass!.Name == "InlineDataAttribute")
            {
                var values = data.ConstructorArguments[0] is { IsNull: false } array ? array.Values.ToArray() : [data.ConstructorArguments[0]];
                if (values.Length > method.Parameters.Length)
                    throw new NotSupportedException("data does not fit");
                found = true;
                var arguments = string.Join(", ", method.Parameters.Select((p, i) => i < values.Length ? $"({Name(p.Type)})({Constant(values[i])})" : "default"));
                yield return (skip + Call(arguments), $"({string.Join(", ", values.Select(v => v.Kind == TypedConstantKind.Array ? "[]" : v.Value))})");
            }
            else if (data.AttributeClass.Name == "MemberDataAttribute")
            {
                var name = (string)data.ConstructorArguments[0].Value!;
                var holder = data.NamedArguments.FirstOrDefault(a => a.Key == "MemberType").Value.Value as INamedTypeSymbol ?? type;
                var member = holder.GetMembers(name).FirstOrDefault() ?? throw new NotSupportedException("data member not found");
                var given = data.ConstructorArguments[1].IsNull ? [] : data.ConstructorArguments[1].Values;
                var rows = $"{Name(holder)}.{name}" + (member is IMethodSymbol ? $"({string.Join(", ", given.Select(Constant))})" : "");
                var arguments = string.Join(", ", method.Parameters.Select((p, i) => $"({Name(p.Type)})row[{i}]"));
                found = true;
                yield return (skip + $"SfahRunner.Rows({rows}, row => {{ {Call(arguments)} }});", $"({name})");
            }
        }
        if (!found)
            throw new NotSupportedException("test data of an unknown kind");
    }

    private static string Result(IMethodSymbol method, string call) => method.ReturnType switch
    {
        { SpecialType: SpecialType.System_Void } when method.IsAsync => throw new NotSupportedException("async void"),
        { SpecialType: SpecialType.System_Void } => call + ";",
        { SpecialType: SpecialType.System_Int32 or SpecialType.System_UInt32 } => $"SfahRunner.Returned({call});",
        { Name: "Task" or "ValueTask" } => $"SfahRunner.Wait({call});",
        _ => "_ = " + call + ";",
    };

    /// <summary>Условия ConditionalFact, ActiveIssue и подобных проверяются во время работы: IsNativeAot и другие знает только сама программа.</summary>
    private string Skip(IMethodSymbol method)
    {
        var text = new StringBuilder();
        foreach (var attribute in method.GetAttributes().Concat(method.ContainingType.GetAttributes()))
        {
            var name = attribute.AttributeClass!.Name;
            if (name is not ("ConditionalFactAttribute" or "ConditionalTheoryAttribute" or "ConditionalClassAttribute" or "ActiveIssueAttribute"))
                continue;
            var holder = attribute.ConstructorArguments.Select(a => a.Kind == TypedConstantKind.Type ? a.Value as ITypeSymbol : null).FirstOrDefault(t => t is not null);
            var members = attribute.ConstructorArguments.LastOrDefault();
            if (members.Kind != TypedConstantKind.Array || members.IsNull || (holder is null && name == "ActiveIssueAttribute"))
                continue;
            holder ??= method.ContainingType;
            var conditions = members.Values.Select(v => (string)v.Value!).Select(m => $"{Name(holder)}.{m}{(holder.GetMembers(m).FirstOrDefault() is IMethodSymbol ? "()" : "")}").ToArray();
            if (conditions.Length > 0)
                text.Append($"if ({(name == "ActiveIssueAttribute" ? "" : "!")}({string.Join(" && ", conditions)})) {{ SfahRunner.Skipped(\"{name[..^9]}\"); return; }} ");
        }
        return text.ToString();
    }

    private string Constant(TypedConstant constant) => constant.Kind switch
    {
        _ when constant.IsNull => "null",
        TypedConstantKind.Enum => $"({Name(constant.Type!)})({SymbolDisplay.FormatPrimitive(constant.Value!, true, false)})",
        TypedConstantKind.Type => $"typeof({Name((ITypeSymbol)constant.Value!)})",
        TypedConstantKind.Array => $"new {Name(constant.Type!)} {{ {string.Join(", ", constant.Values.Select(Constant))} }}",
        _ => constant.Value switch
        {
            float.NaN => "float.NaN",
            float.PositiveInfinity => "float.PositiveInfinity",
            float.NegativeInfinity => "float.NegativeInfinity",
            double.NaN => "double.NaN",
            double.PositiveInfinity => "double.PositiveInfinity",
            double.NegativeInfinity => "double.NegativeInfinity",
            float value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
            double value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "d",
            { } value => $"({constant.Type!.ToDisplayString(s_full)}){SymbolDisplay.FormatPrimitive(value, true, false)}",
            null => "null",
        },
    };
}
