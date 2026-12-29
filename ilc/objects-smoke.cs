#!/usr/bin/env dotnet
// Собственные тесты NativeAOT из репозитория runtime, того же коммита, что и компилятор: обычная сборка против раздельной.
//   mise run ilc:objects-smoke -- [--test имя] [--save]
// Тест прошёл, если программа вернула 100. --save записывает итог с паспортом: ilc/results/objects-smoke.tsv.
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include objects/Separate.cs
#:include ../scripts/lib/Options.cs

const string Folder = "src/runtime/src/tests/nativeaot/SmokeTests";
// Остальные папки не о том, как программа работает: DwarfDump и Determinism сверяют вывод компилятора, ControlFlowGuard и Win32Resources есть только в Windows.
// AttributeTrimming и TrimmingBehaviors целиком о том, что лишнее выброшено, SharedLibrary собирается обычным путём, а MultiModule — проверка IlcMultiModule.
string[] tests =
[
    "UnitTests/UnitTests", "DynamicGenerics/DynamicGenerics", "Exceptions/Exceptions", "Reflection/Reflection", "Reflection/Reflection_FromUsage", "PInvoke/PInvoke",
    "Preinitialization/Preinitialization", "StackTraceMetadata/StackTraceMetadata", "StackTraceMetadata/StackTraceMetadata_Stripped", "FrameworkStrings/Baseline", "FrameworkStrings/UseSystemResourceKeys",
    "HardwareIntrinsics/X64Baseline", "HardwareIntrinsics/X64Avx2",
];

// Вызовы, которые проверяют, что лишнее выброшено или что тело слито с другим. В раздельной сборке этого нет, а программа остановилась бы на первом из них.
(string Test, string File, string Call)[] removal =
[
    .. new[] { "Reflection", "Reflection_FromUsage" }.SelectMany(test => new[]
    {
        "TestSimpleDelegateTargets.Run();", "TestFieldMetadata.Run();", "TestILScanner.Run();", "TestTypesInMethodSignatures.Run();", "TestAttributeExpressions.Run();", "TestNotReflectedIsNotReflectable.Run();",
        "TestStackTraces.Run();", "TestIsValueTypeWithoutTypeHandle.Run();", "TestMethodsNeededFromNativeLayout.Run();", "TestGetUninitializedObject.Run();", "TypeConstructionTest.Run();", "TestContainment.Run();",
    }.Select(call => (test, "Reflection.cs", call))),
    ("UnitTests", "StackTraces.cs", "            if (GetSecretMethod(typeof(TestStackTraceHidden), nameof(HiddenMethod)) != null)\n                throw new Exception();\n"),
    ("UnitTests", "StackTraces.cs", "            if (GetMethodSecretly(typeof(TestLineNumbers), nameof(MethodWithoutMetadata)) != null)\n                throw new Exception();\n"),
    ("StackTraceMetadata", "StackTraceMetadata.cs", "Test108688Regression.Run();"),
    ("X64Baseline", "Program.cs", "return 1;\n            }\n\n            Console.WriteLine();"),
    ("X64Avx2", "Program.cs", "return 1;\n            }\n\n            Console.WriteLine();"),
];

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:objects-smoke -- [--test имя] [--save]", ["--test"], ["--save"]);
    Ilc.Build();
    var source = Host.At("artifacts/ilc/tests");
    if (!Directory.Exists(Path.Combine(source, Folder)))
    {
        Host.Delete(source);
        Host.Run("git", ["init", "-q", source]);
        Host.Run("git", ["-C", source, "remote", "add", "origin", "https://github.com/dotnet/dotnet"]);
        Host.Run("git", ["-C", source, "sparse-checkout", "set", "--cone", Folder]);
        Host.Run("git", ["-C", source, "fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", Ilc.Commit]);
        Host.Run("git", ["-C", source, "checkout", "-q", "FETCH_HEAD"]);
    }
    List<string> rows = ["test\trelease\tseparate\tremoved\tfallback\tdetail"];
    foreach (var test in tests.Where(test => options["--test"] is not { } only || test.EndsWith("/" + only, StringComparison.Ordinal)))
    {
        var name = Path.GetFileName(test);
        var subject = new Subject(name, name, null, null, ".", name, "", "", "");
        string[] work = [.. new[] { "release", "separate" }.Select(kind => Prepare(source, test, kind, removal))];
        var release = Run(Attempt(() => Separate.Release(work[0], subject)), work[0]);
        Published? published = null;
        var separate = Run(Attempt(() => (published = Separate.Publish(work[1], subject, Host.At("artifacts/ilc/cache"))).Program), work[1]);
        // Вместо всего вывода — последняя строка: на ней тест и остановился.
        rows.Add(string.Join('\t', name, release.Code, separate.Code, removal.Count(row => row.Test == name), published?.Fallback ?? "", separate.Code == release.Code ? "" : separate.Text.Trim().Split('\n')[^1].Replace('\t', ' ')));
        Console.WriteLine(rows[^1]);
        if (separate.Code != 100)
            Console.WriteLine(separate.Text.Length > 3000 ? separate.Text[^3000..] : separate.Text);
    }
    if (!options.Has("--save"))
        return;
    var data = Host.At("ilc/results/objects-smoke.tsv");
    File.WriteAllLines(data, rows);
    Provenance.Write([data], "mise run ilc:objects-smoke -- --save", [("dotnet", $"https://github.com/dotnet/dotnet {Ilc.Commit}")], [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/objects-smoke.cs", "ilc/warm"]);
});

// Проекты тестов рассчитаны на сборку репозитория runtime. Здесь им хватает нескольких свойств.
// MULTIMODULE_BUILD ставит и сам runtime, когда каждая сборка компилируется отдельно: часть проверок рассчитана на анализ всей программы.
static string Prepare(string source, string test, string kind, (string Test, string File, string Call)[] removal)
{
    var directory = Host.At($"artifacts/ilc/work/smoke/{Path.GetFileName(test)}-{kind}");
    Host.Delete(directory);
    Host.Copy(Path.Combine(source, Folder, Path.GetDirectoryName(test)!), directory, "bin", "obj");
    foreach (var (_, file, call) in removal.Where(row => kind == "separate" && row.Test == Path.GetFileName(test)))
    {
        var path = Path.Combine(directory, file);
        var text = File.ReadAllText(path);
        if (!text.Contains(call, StringComparison.Ordinal))
            throw new Refusal($"{path}: нет вызова {call}");
        File.WriteAllText(path, text.Replace(call, call.Contains('{') || call.Contains('}') ? "}" : ""));
    }
    // В папке бывает несколько проектов, их промежуточные файлы не должны встретиться.
    foreach (var other in Directory.GetFiles(directory, "*.csproj").Where(file => !test.StartsWith("Trimming", StringComparison.Ordinal) && !test.StartsWith("MultiModule", StringComparison.Ordinal) && Path.GetFileNameWithoutExtension(file) != Path.GetFileName(test)))
        File.Delete(other);
    File.WriteAllText(Path.Combine(directory, "Directory.Build.props"), $$"""
        <Project>
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <LangVersion>preview</LangVersion>
            <RuntimeIdentifier>linux-x64</RuntimeIdentifier>
            <PublishAot Condition="!$(MSBuildProjectName.EndsWith('Library'))">true</PublishAot>
            <EnableDefaultItems>false</EnableDefaultItems>
            <BaseIntermediateOutputPath>$(MSBuildThisFileDirectory)obj/$(MSBuildProjectName)/</BaseIntermediateOutputPath>
            <IntermediateOutputPath>$(MSBuildThisFileDirectory)obj/$(MSBuildProjectName)/$(Configuration)/net11.0/linux-x64/</IntermediateOutputPath>
            <AppendTargetFrameworkToIntermediateOutputPath>false</AppendTargetFrameworkToIntermediateOutputPath>
            <AppendRuntimeIdentifierToIntermediateOutputPath>false</AppendRuntimeIdentifierToIntermediateOutputPath>
            <EmbedUntrackedSources>false</EmbedUntrackedSources>
            <SeparateSymbol Condition="'{{kind}}' == 'separate'">MULTIMODULE_BUILD</SeparateSymbol>
            <DefineConstants>$(DefineConstants);$(SeparateSymbol)</DefineConstants>
            <TestLibraryProjectPath>$(MSBuildThisFileDirectory)TestLibrary/EmptyLibrary.csproj</TestLibraryProjectPath>
          </PropertyGroup>
        </Project>
        """);
    Directory.CreateDirectory(Path.Combine(directory, "TestLibrary"));
    File.WriteAllText(Path.Combine(directory, "TestLibrary/EmptyLibrary.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
    Probe.Run("dotnet", ["restore", "-r", "linux-x64", "-p:Configuration=Release", Path.Combine(directory, Path.GetFileName(test) + ".csproj")], directory, Ilc.Quiet).Require();
    var native = Path.Combine(directory, "PInvokeNative.cpp");
    if (File.Exists(native))
        Probe.Run("clang", ["-shared", "-fPIC", "-O1", "-w", native, "-o", Path.Combine(directory, "libPInvokeNative.so")], directory).Require();
    return directory;
}

static (string Program, string Error) Attempt(Func<string> build)
{
    try
    {
        return (build(), "");
    }
    catch (Refusal refusal)
    {
        return ("", string.Join('\n', refusal.Message.Split('\n').Where(line => line.Contains("error", StringComparison.OrdinalIgnoreCase)).DefaultIfEmpty(refusal.Message)));
    }
}

static (int Code, string Text) Run((string Program, string Error) built, string directory)
{
    if (built.Program.Length == 0)
        return (-1, "does not build: " + built.Error);
    var library = Path.Combine(directory, "libPInvokeNative.so");
    if (File.Exists(library))
        File.Copy(library, Path.Combine(Path.GetDirectoryName(built.Program)!, Path.GetFileName(library)), overwrite: true);
    var answer = Probe.Run(built.Program, [], Path.GetDirectoryName(built.Program), seconds: 300);
    return (answer.Code, answer.Text);
}
