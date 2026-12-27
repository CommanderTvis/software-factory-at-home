#!/usr/bin/env dotnet
// Проверки кеша публикаций на малом примере. Каждый ответ сверяется с чистой обычной сборкой тех же исходников в той же папке.
//   mise run publish:check                 все случаи
//   mise run publish:check -- <имя> ...    названные
//   mise run publish:prove                 каждый случай ещё раз с известной ошибкой: он обязан её найти
//   mise run publish:check -- --record     записать итог в publish/results с паспортом, вместе с --prove и --random тоже
//   mise run publish:check -- --random 20 [--seed 1]    случайные правки подряд
#:include lib/Trial.cs
#:include ../scripts/lib/Options.cs

using System.Collections.Concurrent;
using System.Diagnostics;

return Host.Script(() =>
{
    var options = new Options(args, "mise run publish:check -- [случай ...] [--prove] [--random число] [--seed число] [--jobs число] [--record]",
        values: ["--random", "--seed", "--jobs"], flags: ["--prove", "--record"]);
    var isProof = options.Has("--prove");
    string[] code = ["src", "publish/src", "publish/logger", "publish/front", "publish/mini", "publish/lib"];
    if (options.Has("--record"))
        Provenance.Require(code);
    var setup = Setup.Build(isPlanted: true);
    var folder = Directory.CreateTempSubdirectory("sfah-publish-").FullName;
    try
    {
        var cases = options["--random"] is { } count
            ? [new Case("random", "", IsNative: false, trial => Cases.Random(trial, int.Parse(count), int.Parse(options["--seed"] ?? "1")))]
            : Cases.All.Where(one => options.Rest.Count == 0 || options.Rest.Contains(one.Name)).Where(one => !isProof || one.Bug.Length > 0).ToArray();
        if (cases.Length == 0)
            throw new Refusal($"нет такого случая, есть: {string.Join(", ", Cases.All.Select(one => one.Name))}");
        var failures = new ConcurrentBag<string>();
        var lines = new ConcurrentBag<string>();
        Parallel.ForEach(cases, new ParallelOptions { MaxDegreeOfParallelism = int.Parse(options["--jobs"] ?? "3") }, one =>
        {
            var watch = Stopwatch.StartNew();
            string? found = null;
            try
            {
                one.Run(new Trial(setup, Path.Combine(folder, one.Name), one.IsNative, isProof ? one.Bug : null));
            }
            catch (Exception error)
            {
                // С ошибкой внутри негоден и отказ самой сборки: пользователь получил бы его там, где обычная команда проходит.
                found = error is Mismatch or Refusal ? error.Message : error.ToString();
            }
            var isGood = isProof == found is not null;
            Console.WriteLine($"{(isGood ? "ок    " : "ОШИБКА")} {one.Name,-18} {watch.Elapsed.TotalSeconds,5:0.0} с{(isProof ? $"  ошибка {one.Bug} {(isGood ? "найдена" : "НЕ найдена")}: {found?.Split('\n')[0]}" : found is null ? "" : $"\n{found}")}");
            lines.Add($"{one.Name}\t{(isProof ? one.Bug : "")}\t{(isGood ? "good" : "bad")}\t{watch.Elapsed.TotalSeconds:0.0}");
            if (!isGood)
                failures.Add(one.Name);
        });
        if (!failures.IsEmpty)
            throw new Refusal($"не прошли: {string.Join(", ", failures.Order())}");
        if (options.Has("--record"))
        {
            var kind = options["--random"] is not null ? "random" : isProof ? "planted" : "cases";
            var file = Host.At($"publish/results/checks-{kind}.tsv");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, string.Join("\n", ["case\tplanted\tresult\tseconds", .. Cases.Steps.IsEmpty ? lines.Order(StringComparer.Ordinal) : Cases.Steps.Order(StringComparer.Ordinal)]) + "\n");
            Provenance.Write([file], $"mise run publish:check -- {string.Join(' ', args)}", [("example", "publish/mini")], [("sdk", Host.Output("dotnet", "--version").Trim())], code);
            Console.WriteLine(file);
        }
        Console.WriteLine($"{(isProof ? "найдены все известные ошибки" : "все случаи прошли")}: {cases.Length}");
    }
    finally
    {
        Host.Delete(folder);
    }
});

/// <param name="Bug">Известная ошибка, которую случай обязан найти, см. planted() в publish/src/mod.rs.</param>
internal sealed record Case(string Name, string Bug, bool IsNative, Action<Trial> Run);

internal static class Cases
{
    /// <summary>Шаги случайных правок для записи: каждый сверен с чистой сборкой.</summary>
    public static readonly ConcurrentBag<string> Steps = [];

    private const string Words = """
        <root>
          <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
          <resheader name="version"><value>2.0</value></resheader>
          <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>
          <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>
          <data name="Hello"><value>hello</value></data>
        </root>
        """;

    /// <summary>Проект спрашивает у git версию и пишет её в атрибут.</summary>
    private static void Describe(Trial trial, string value) => trial.Edit("App/App.csproj", "<!-- extra -->", $"""
        <Target Name="Describe" BeforeTargets="GetAssemblyAttributes">
            <Exec Command="git describe --always --tags --abbrev=8" ConsoleToMsBuild="true"><Output TaskParameter="ConsoleOutput" PropertyName="Described" /></Exec>
            <ItemGroup><AssemblyMetadata Include="Day" Value="{value}" /></ItemGroup>
          </Target>
        """);

    /// <summary>Генератор в самом репозитории. Программа печатает то, что он вычислил.</summary>
    /// <param name="value">Выражение, из которого он делает строку. Ему видна <c>compilation</c>.</param>
    /// <param name="objection">Когда возражает анализатор: выражение от <c>stamp</c>.</param>
    private static void Generate(Trial trial, string value, string objection = "false")
    {
        trial.Write("Made/Made.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><LangVersion>latest</LangVersion><NoWarn>$(NoWarn);RS1036;RS1038;RS1041;RS2008</NoWarn></PropertyGroup>
              <ItemGroup>
                <Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.dll" Private="false" />
                <Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.CSharp.dll" Private="false" />
              </ItemGroup>
            </Project>
            """);
        trial.Write("Made/Made.cs", $$"""
            using System.Collections.Immutable;
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.Diagnostics;

            [Generator]
            public sealed class Maker : IIncrementalGenerator
            {
                public static string Attribute(IAssemblySymbol assembly, string name) => assembly.GetAttributes()
                    .Where(one => one.ConstructorArguments.Length > 0 && (one.AttributeClass!.Name == name || one.ConstructorArguments[0].Value as string == name))
                    .Select(one => (string)one.ConstructorArguments[^1].Value!).FirstOrDefault() ?? "";

                public static int Sum(string text) => text.Aggregate(7, (sum, c) => sum * 31 + c);

                public void Initialize(IncrementalGeneratorInitializationContext context) => context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
                    output.AddSource("made.cs", "internal static class Made { public static string Text() => \"" + {{value}} + "\"; }"));
            }

            [DiagnosticAnalyzer(LanguageNames.CSharp)]
            public sealed class Critic : DiagnosticAnalyzer
            {
                private static readonly DiagnosticDescriptor s_rule = new("MADE001", "stamp", "The stamp is not allowed", "Made", DiagnosticSeverity.Error, true);
                public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [s_rule];

                public override void Initialize(AnalysisContext context)
                {
                    context.EnableConcurrentExecution();
                    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
                    context.RegisterCompilationAction(one =>
                    {
                        var stamp = Maker.Attribute(one.Compilation.Assembly, "VersionStamp");
                        if ({{objection}})
                            one.ReportDiagnostic(Diagnostic.Create(s_rule, Location.None));
                    });
                }
            }
            """);
        trial.Edit("App/App.csproj", "<ProjectReference Include=\"../Lib/Lib.csproj\" />",
            "<ProjectReference Include=\"../Lib/Lib.csproj\" />\n    <ProjectReference Include=\"../Made/Made.csproj\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" />");
        trial.Edit("App/Program.cs", "#if LOUD", "Console.WriteLine($\"made {Made.Text()}\");\n#if LOUD");
        trial.Commit("generator");
    }

    private const string Stamped = "Sum(Attribute(compilation.Assembly, \"VersionStamp\"))";

    public static readonly Case[] All =
    [
        // Генератор вычисляет что-то из штампа: вписать новый в готовую программу нельзя.
        new("generator-of-stamp", "front", true, trial =>
        {
            Generate(trial, Stamped);
            trial.Miss();
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Verify(trial.Miss());
        }),
        // Генератор есть, но штамп ему не важен. В соседней рабочей копии папок obj нет, входы берутся из хранилища.
        new("generator-of-other", "", true, trial =>
        {
            Generate(trial, "compilation.AssemblyName");
            trial.Miss();
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Verify(trial.Hit(), Likeness.Stamped);
            var other = trial.Worktree("other-longer-name");
            other.VersionStamp = "2028-03-04+0a1b2c3d4e5f";
            other.Verify(other.Hit(), Likeness.Moved);
        }),
        // Генератор берёт коммит из атрибута чужой сборки, на которую ссылается проект.
        new("generator-of-reference", "front-references", true, trial =>
        {
            trial.Edit("Directory.Build.props", "<IncludeSourceRevisionInInformationalVersion>false", "<IncludeSourceRevisionInInformationalVersion Condition=\"'$(MSBuildProjectName)' == 'Lib'\">true</IncludeSourceRevisionInInformationalVersion>\n    <IncludeSourceRevisionInInformationalVersion Condition=\"'$(MSBuildProjectName)' != 'Lib'\">false");
            Generate(trial, "Sum(Attribute(compilation.SourceModule.ReferencedAssemblySymbols.First(one => one.Name == \"Lib\"), \"AssemblyInformationalVersionAttribute\"))");
            trial.Miss();
            trial.Commit("empty");
            trial.Verify(trial.Both());
        }),
        // Вторая сборка проект с генератором не компилировала: с чем работал компилятор, известно только от первой.
        new("generator-not-run", "front-skipped", true, trial =>
        {
            Generate(trial, Stamped);
            trial.Miss();
            trial.Write("Data/more.txt", "more");
            trial.Miss();
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Verify(trial.Miss());
        }),
        // Анализатор против нового штампа. Программы он не меняет, поэтому один ответ до его слова уходит, а следующий уже нет.
        new("analyzer-of-stamp", "front-analyzers", true, trial =>
        {
            Generate(trial, "compilation.AssemblyName", "stamp.StartsWith(\"2027\")");
            trial.Miss();
            trial.VersionStamp = "2028-03-04+0a1b2c3d4e5f";
            trial.Hit();
            trial.Settle();
            trial.Hit();
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Hit();
            trial.Settle();
            trial.Verify(trial.Both());
        }),
        // Незнакомая программа считает что-то по входу компилятора, где лежит и штамп.
        new("program-of-stamp", "weaver", true, trial =>
        {
            trial.Edit("App/App.csproj", "<Target Name=\"NativeFile\" AfterTargets=\"Native\">", """
                <Target Name="Sum" BeforeTargets="ComputeResolvedFilesToPublishList">
                    <Exec Command="cksum &lt; $(IntermediateOutputPath)App.AssemblyInfo.cs &gt; $(IntermediateOutputPath)sum.txt" />
                    <ItemGroup><ResolvedFileToPublish Include="$(IntermediateOutputPath)sum.txt" RelativePath="sum.txt" CopyToPublishDirectory="PreserveNewest" /></ItemGroup>
                  </Target>
                  <Target Name="NativeFile" AfterTargets="Native">
                """);
            trial.Commit("sum");
            trial.Miss();
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Verify(trial.Miss());
        }),
        // Скрипт испортил результат сразу после ответа, пока хранилище ещё наполняется.
        new("output-spoiled", "capture", false, trial =>
        {
            trial.Both().Require();
            File.WriteAllText(trial.At("out/Lib.dll"), "not a library");
            if (trial.Settle() is { } note)
                throw new Refusal($"результат не запомнен: {note}");
            trial.Verify(trial.Hit());
        }),
        new("same", "present", false, trial =>
        {
            trial.Verify(trial.Miss());
            trial.Hit();
            // Файл в папке результата испортили: он обязан вернуться.
            File.WriteAllText(trial.At("out/Lib.dll"), "not a library");
            trial.Verify(trial.Hit());
        }),
        new("output-deleted", "mode", false, trial =>
        {
            trial.Miss();
            Host.Delete(trial.At("out"));
            trial.Verify(trial.Hit());
        }),
        new("obj-deleted", "warnings", false, trial =>
        {
            trial.Miss();
            trial.Clean();
            var answer = trial.Hit();
            if (!Trial.Messages(answer.Text).Any())
                throw new Mismatch("предупреждения сборки не повторены");
            trial.Verify(answer);
        }),
        new("worktree", "root", false, trial =>
        {
            trial.Miss();
            var other = trial.Worktree("other-longer-name");
            var answer = other.Hit();
            foreach (var file in Host.Files(other.At("App/obj")))
                if (File.ReadAllText(file).Contains(trial.Root + "/", StringComparison.Ordinal))
                    throw new Mismatch($"{Path.GetFileName(file)} называет чужую рабочую копию");
            other.SameAs(trial);
            other.Verify(answer, Likeness.Moved);
        }),
        new("worktree-native", "", true, trial =>
        {
            trial.Miss();
            var other = trial.Worktree("other-longer-name");
            var answer = other.Hit();
            other.SameAs(trial);
            other.Verify(answer, Likeness.Moved);
        }),
        // Проект прячет путь рабочей копии сам, и тогда готовое совпадает с чистой сборкой на новом месте до байта.
        new("worktree-mapped", "", true, trial =>
        {
            trial.Edit("Directory.Build.props", "<Nullable>", "<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap>\n    <Nullable>");
            trial.Commit("map");
            trial.Miss();
            var other = trial.Worktree("other-longer-name");
            other.Verify(other.Hit());
        }),
        new("path-in-program", "bound", false, trial =>
        {
            trial.Write("Lib/Where.cs", "namespace Lib;\npublic static class Where { public static string Am([System.Runtime.CompilerServices.CallerFilePath] string path = \"\") => path; }\n");
            trial.Edit("App/Program.cs", "int unused = 0;", "int unused = 0;\nConsole.WriteLine(Lib.Where.Am());");
            trial.Commit("path");
            trial.Miss();
            var other = trial.Worktree("other");
            other.Verify(other.Both());
        }),
        new("branch", "leftover", false, trial =>
        {
            trial.Miss();
            trial.Git("checkout", "-q", "-b", "other");
            trial.Write("Data/second.txt", "two");
            trial.Edit("Lib/Value.cs", "1001", "2002");
            trial.Commit("second");
            trial.Verify(trial.Miss());
            trial.Git("checkout", "-q", "-");
            // Файл с другой ветки ушёл вместе с ней.
            trial.Verify(trial.Hit());
        }),
        new("same-size-and-time", "time", false, trial =>
        {
            Old(trial, "Lib/Value.cs");
            // Отпечаток только что изменённого файла не запоминается.
            Thread.Sleep(3000);
            trial.Miss();
            var time = File.GetLastWriteTimeUtc(trial.At("Lib/Value.cs"));
            trial.Edit("Lib/Value.cs", "1001", "3003");
            File.SetLastWriteTimeUtc(trial.At("Lib/Value.cs"), time);
            trial.Verify(trial.Both());
        }),
        new("older-source", "refresh", false, trial =>
        {
            // obj собран обычной командой, а потом исходник сменился на файл со старым временем, как после распаковки архива.
            trial.Both(isOurs: false).Require();
            trial.Edit("Lib/Value.cs", "1001", "4004");
            Old(trial, "Lib/Value.cs");
            trial.Miss();
            Host.Delete(trial.At("out"));
            trial.Verify(trial.Both());
        }),
        new("ignored-source", "ignored", false, trial =>
        {
            trial.Write("App/gen/Extra.cs", "internal static class Extra { public const int Value = 1; }\n");
            trial.Edit("App/Program.cs", "int unused = 0;", "int unused = 0;\nConsole.WriteLine(Extra.Value);");
            trial.Miss();
            trial.Write("App/gen/Extra.cs", "internal static class Extra { public const int Value = 2; }\n");
            trial.Verify(trial.Both());
        }),
        // Проект кладёт библиотеку на C рядом с исходниками, в папку, которой нет в git.
        new("product-among-sources", "products", false, trial =>
        {
            trial.Edit("App/App.csproj", "$(IntermediateOutputPath)libminihash.so", "../native/built/libminihash.so");
            trial.Edit("App/App.csproj", "<Exec Command=\"clang", "<MakeDir Directories=\"../native/built\" />\n    <Exec Command=\"clang");
            File.AppendAllText(trial.At(".gitignore"), "built/\n");
            trial.Commit("built");
            trial.Miss();
            trial.Hit();
            var other = trial.Worktree("other");
            var answer = other.Hit();
            other.SameAs(trial);
            // Чужой файл в той же папке — уже вход: обычная сборка взяла бы его.
            trial.Write("native/built/libminihash.so", "not a library");
            File.SetLastWriteTimeUtc(trial.At("native/built/libminihash.so"), DateTime.UtcNow.AddDays(1));
            var after = trial.Both();
            if (Trial.IsHit(after))
                throw new Mismatch("подменённая библиотека не замечена");
        }),
        new("native-source", "native", false, trial =>
        {
            trial.Miss();
            trial.Edit("native/hash.c", "1001", "5005");
            trial.Verify(trial.Both());
        }),
        new("package-version", "restore", false, trial =>
        {
            trial.Miss();
            trial.Edit("App/App.csproj", """<PackageReference Include="Serilog" Version="4.4.2" />""", "");
            trial.Edit("App/Program.cs", """Console.WriteLine($"log {typeof(Serilog.Log).Assembly.GetName().Version}");""", "");
            trial.Verify(trial.Both());
        }),
        new("package-content", "packages", false, trial =>
        {
            // Своя папка пакетов: общую менять нельзя.
            var packages = Path.GetFullPath(trial.At("../packages"));
            var common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");
            Host.Copy(Path.Combine(common, "serilog/4.4.2"), Path.Combine(packages, "serilog/4.4.2"));
            trial.Environment["NUGET_PACKAGES"] = packages;
            trial.Miss();
            foreach (var library in Host.Files(Path.Combine(packages, "serilog/4.4.2/lib")).Where(file => file.EndsWith(".dll", StringComparison.Ordinal)).ToList())
                File.AppendAllText(library, "changed");
            trial.Verify(trial.Both());
        }),
        new("day-old-restore", "yesterday", false, trial =>
        {
            trial.Miss();
            foreach (var record in Host.Files(Path.Combine(trial.Home, "cache/publish/records")).Where(file => file.EndsWith(".json", StringComparison.Ordinal)).ToList())
                File.WriteAllText(record, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(record), "\"built\":(\\d+)", match => $"\"built\":{long.Parse(match.Groups[1].Value) - 2 * 24 * 3600}"));
            // На своём месте и обычное восстановление сеть не спрашивает.
            trial.Hit();
            trial.Clean(withOutput: false);
            var answer = trial.Restore();
            answer.Require();
            if (!answer.Text.Contains("running dotnet restore", StringComparison.Ordinal))
                throw new Mismatch("восстановление двухдневной давности отдано без проверки уязвимостей");
        }),
        new("environment", "environment", false, trial =>
        {
            trial.Environment["FLAVOR"] = "sweet";
            trial.Miss();
            trial.Environment["FLAVOR"] = "salt";
            trial.Verify(trial.Both());
        }),
        new("options", "options", false, trial =>
        {
            trial.Miss();
            trial.Properties.Add("-p:Greeting=LOUD");
            trial.Verify(trial.Both());
        }),
        new("processor", "processor", false, trial =>
        {
            trial.Miss();
            trial.Environment["SFAH_PUBLISH_PROCESSOR"] = "another";
            trial.Miss();
        }),
        new("commit", "commit", false, trial =>
        {
            trial.Edit("App/App.csproj", "<!-- extra -->", """
                <Target Name="Describe" BeforeTargets="GetAssemblyAttributes">
                    <Exec Command="git rev-parse HEAD" ConsoleToMsBuild="true"><Output TaskParameter="ConsoleOutput" PropertyName="Head" /></Exec>
                    <ItemGroup><AssemblyMetadata Include="Day" Value="$(Head)" /></ItemGroup>
                  </Target>
                """);
            trial.Commit("describe");
            trial.Miss();
            trial.Commit("empty");
            trial.Verify(trial.Both());
        }),
        // Имя ветки SDK узнаёт сам, без команды git.
        new("branch-name", "branch", false, trial =>
        {
            trial.Edit("App/App.csproj", "<!-- extra -->", """
                <Target Name="Describe" BeforeTargets="GetAssemblyAttributes" DependsOnTargets="InitializeSourceControlInformation">
                    <ItemGroup><AssemblyMetadata Include="Day" Value="$(SourceBranchName)" /></ItemGroup>
                  </Target>
                """);
            trial.Commit("describe");
            trial.Miss();
            trial.Hit();
            trial.Branch("other");
            trial.Verify(trial.Miss());
        }),
        // У каждой рабочей копии своя ветка. Пакет SourceLink её не читает, поэтому готовое годится и там.
        new("source-link", "", false, trial =>
        {
            trial.Edit("App/App.csproj", "<!-- extra -->", """<ItemGroup><PackageReference Include="Microsoft.SourceLink.GitHub" Version="1.1.1" PrivateAssets="All" /></ItemGroup>""");
            // И текстовые ресурсы: задача для них называет в журнале программу, которой не запускает.
            trial.Write("Lib/Words.resx", Words);
            trial.Commit("link");
            trial.Miss();
            var other = trial.Worktree("other-longer-name");
            var answer = other.Hit();
            other.SameAs(trial);
            other.Verify(answer, Likeness.Moved);
            trial.Commit("empty");
            trial.Verify(trial.Both());
        }),
        // Ответ git становится только атрибутом, и новый коммит вписывается в готовое: в программу и в подписанную сборку с переводами.
        new("commit-in-attributes", "signature", true, trial =>
        {
            Describe(trial, "$([System.String]::Copy('$(Described)').Replace('a', 'z').Trim())");
            trial.Edit("Directory.Build.props", "<IncludeSourceRevisionInInformationalVersion>false", "<IncludeSourceRevisionInInformationalVersion>true");
            File.Copy(Host.At("tests/signing.snk"), trial.At("signing.snk"));
            trial.Edit("Lib/Lib.csproj", "<ItemGroup>", "<PropertyGroup><SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>../signing.snk</AssemblyOriginatorKeyFile></PropertyGroup>\n  <ItemGroup>");
            foreach (var name in new[] { "Lib/Words.resx", "Lib/Words.de.resx" })
                trial.Write(name, Words);
            trial.Commit("describe");
            // Без буквы a поправленный ответ совпадает с началом полного коммита, который лежит рядом. С ней различаются.
            trial.Commit(id => !id.Contains('a'));
            trial.Miss();
            trial.Commit(id => id.Contains('a'));
            trial.Verify(trial.Hit(), Likeness.Renewed);
            // Ответ другой длины не помещается.
            trial.Tag("v1");
            trial.Verify(trial.Miss());
        }),
        // Коммит внутри штампа, который дала команда: сменился только он, штамп остаётся каким был.
        new("commit-inside-stamp", "nested", true, trial =>
        {
            Describe(trial, "$(Described)");
            trial.Commit("describe");
            trial.VersionStamp = $"2026-01-01+{trial.Head}";
            trial.Miss();
            trial.Commit("empty");
            trial.Verify(trial.Hit(), Likeness.Renewed);
        }),
        new("commit-changed-by-project", "commit-use", true, trial =>
        {
            Describe(trial, "$([System.String]::Copy('$(Described)').Insert(3, '-'))");
            trial.Commit("describe");
            trial.Miss();
            trial.Commit("empty");
            trial.Verify(trial.Both());
        }),
        new("commit-unused", "", false, trial =>
        {
            trial.Miss();
            trial.Commit("empty");
            trial.Verify(trial.Hit());
        }),
        new("stamp", "stamp-old", true, trial =>
        {
            trial.Verify(trial.Miss());
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Verify(trial.Hit(), Likeness.Stamped);
        }),
        new("stamp-in-code", "stamp-use", true, trial =>
        {
            trial.Edit("App/App.csproj", "<!-- extra -->", """<ItemGroup><AssemblyMetadata Include="Day" Value="$(VersionStamp.Replace('2026', 'last ').Replace('2027', 'this '))" /></ItemGroup>""");
            trial.Miss();
            trial.VersionStamp = "2027-02-03+fedcba987654";
            trial.Verify(trial.Both(), Likeness.Stamped);
        }),
        new("damaged-store", "damaged", false, trial =>
        {
            trial.Miss();
            foreach (var file in Host.Files(Path.Combine(trial.Home, "cache/publish/files")).ToList())
                File.AppendAllText(file, "x");
            Host.Delete(trial.At("out"));
            trial.Verify(trial.Both());
        }),
        new("edit-during-build", "race", false, trial =>
        {
            var hold = Path.Combine(trial.Home, "hold");
            Directory.CreateDirectory(trial.Home);
            trial.Environment["HOLD"] = hold;
            var before = File.ReadAllText(trial.At("Lib/Value.cs"));
            var build = Task.Run(() => trial.Both());
            while (!File.Exists(hold + ".ready"))
            {
                if (build.IsCompleted)
                    throw new Refusal($"сборка не дошла до остановки\n{build.Result.Text}");
                Thread.Sleep(50);
            }
            trial.Edit("Lib/Value.cs", "1001", "6006");
            File.WriteAllText(hold + ".go", "");
            build.Result.Require();
            trial.Write("Lib/Value.cs", before);
            Host.Delete(trial.At("out"));
            trial.Verify(trial.Both());
        }),
        new("error", "", false, trial =>
        {
            trial.Miss();
            trial.Edit("Lib/Value.cs", "1001", "\"wrong\"");
            trial.Verify(trial.Both());
            // Ошибка не запоминается, а после починки прежний результат снова годится.
            trial.Edit("Lib/Value.cs", "\"wrong\"", "1001");
            trial.Verify(trial.Hit());
        }),
    ];

    private static void Old(Trial trial, string name) => File.SetLastWriteTimeUtc(trial.At(name), DateTime.UtcNow.AddDays(-30));

    /// <summary>Случайные правки, возвраты к прежнему, удаление результатов. После каждого шага ответ сверяется с чистой сборкой.</summary>
    public static void Random(Trial trial, int steps, int seed)
    {
        var random = new Random(seed);
        var hits = 0;
        trial.Both().Require();
        for (var step = 1; step <= steps; step++)
        {
            string done;
            switch (random.Next(9))
            {
                case 0:
                    trial.Write("Lib/Value.cs", System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(trial.At("Lib/Value.cs")), "=> \\d+", $"=> {1000 + random.Next(4)}"));
                    done = "a constant in C#";
                    break;
                case 1:
                    trial.Write("Lib/text.res", $"embedded {random.Next(3)}");
                    done = "an embedded file";
                    break;
                case 2:
                    trial.Write("native/hash.c", $"int Hash(int value) {{ return value * 31 + {random.Next(3)}; }}\n");
                    done = "C code";
                    break;
                case 3:
                    trial.Write($"Data/extra{random.Next(2)}.txt", $"{random.Next(3)}");
                    done = "a new or changed content file";
                    break;
                case 4:
                    foreach (var file in Directory.GetFiles(trial.At("Data"), "extra*"))
                        File.Delete(file);
                    done = "content files deleted";
                    break;
                case 5:
                    trial.Commit($"step {step}");
                    done = "an empty commit";
                    break;
                case 6:
                    trial.Clean(withOutput: random.Next(2) == 0);
                    done = "obj and bin deleted";
                    break;
                case 7:
                    trial.Environment["FLAVOR"] = $"flavor {random.Next(2)}";
                    done = "an environment variable";
                    break;
                default:
                    foreach (var file in Host.Sources(trial.Root).Where(file => !file.Contains("/.git/") && !file.Contains("/out/")).ToList())
                        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-random.Next(100)));
                    done = "all file times";
                    break;
            }
            var answer = trial.Both();
            var isHit = Trial.IsHit(answer);
            hits += isHit ? 1 : 0;
            Console.WriteLine($"  {step}: {done}, {(isHit ? "готовое" : "сборка")}");
            // Чистая сборка для сверки ставит на место папок obj свои, и следующий шаг идёт от них.
            trial.Verify(answer);
            Steps.Add($"{step:000} {done}\t{(isHit ? "store" : "build")}\tgood\t{answer.Seconds:0.0}");
        }
        Console.WriteLine($"  готовое отдано {hits} раз из {steps}");
    }
}
