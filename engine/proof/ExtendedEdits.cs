using System.Text.RegularExpressions;

/// <summary>
/// Обёртка над решением Zoo с дополнительными файлами и правками, которых нет в базовых <see cref="Edits"/>:
/// файлы проекта, Directory.Build.props над и под проектом, .editorconfig, global.json, ресурсы, связанные файлы
/// вне проекта, символические ссылки, смена времени без смены содержимого и наоборот, исчезновение файлов,
/// переименования только по регистру, переключение коммитов git, переменные окружения, смена TargetFramework
/// и версии пакетов вверх и вниз.
/// </summary>
internal sealed class ExtendedEdits
{
    private readonly string _root;
    private readonly string _parent;
    private readonly string _outside;
    private readonly string _shared;
    private readonly string _symOutside;
    private readonly Random _random;
    private readonly Edits _base;
    private int _number;
    private readonly List<string> _commits = [];
    private int _commitIndex;

    public string Root => _root;
    public string Parent => _parent;
    public string Outside => _outside;
    public Dictionary<string, string?> Env { get; } = new(StringComparer.Ordinal);
    public string Sdk { get; private set; }
    private readonly string _otherSdk;
    private readonly bool _skipKnown;

    public ExtendedEdits(string root, string parent, string outside, string sdk, Random random, bool skipKnown = false)
    {
        _root = root;
        _parent = parent;
        _outside = outside;
        _shared = Path.Combine(root, "shared");
        _symOutside = Path.Combine(outside, "symdir_target");
        Sdk = sdk;
        _otherSdk = sdk.StartsWith("11.", StringComparison.Ordinal) ? "10.0.404" : "11.0.100";
        _random = random;
        _skipKnown = skipKnown;
        _base = new Edits(root, new Random(random.Next()));
    }

    private string At(string path) => Path.Combine(_root, path);

    private string Git(params string[] arguments) =>
        Probe.Run("git", ["-C", _root, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", .. arguments]).Text;

    private T Pick<T>(IReadOnlyList<T> values) => values[_random.Next(values.Count)];

    private static bool Generated(string path) =>
        path.Split(Path.DirectorySeparatorChar) is var parts && (parts.Contains("obj") || parts.Contains("bin") || parts.Contains("plugins"));

    private string[] Sources() =>
        [.. new[] { "Core", "Data", "Web", "App", "Plugin", "Tests" }
            .Where(project => Directory.Exists(At(project)))
            .SelectMany(project => Directory.GetFiles(At(project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !Generated(path))
            .Order(StringComparer.Ordinal)];

    /// <summary>Добавляет к базовому Zoo фикстуры для новых видов правок. Вызывать до первого git commit.</summary>
    public static void InstallFixtures(string root, string outside, string sdk)
    {
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(root, "shared"));
        Directory.CreateDirectory(Path.Combine(outside, "symdir_target"));

        // Связанный файл внутри репозитория, но вне проекта.
        File.WriteAllText(Path.Combine(root, "shared", "SharedLinked.cs"),
            "namespace Shared;\n\npublic static class SharedLinked\n{\n    public static string Value() => \"shared-0001\";\n}\n");

        // Связанный файл вне корня worktree (для проверки учёта внешних файлов).
        File.WriteAllText(Path.Combine(outside, "OutsideLinked.cs"),
            "namespace Outside;\n\npublic static class OutsideLinked\n{\n    public static string Value() => \"outside-0001\";\n}\n");
        File.WriteAllText(Path.Combine(outside, "ext.txt"), "ext-0001\n");

        // Цели для символических ссылок.
        File.WriteAllText(Path.Combine(root, "shared", "SymA.cs"),
            "namespace Sym;\n\npublic static class SymTarget\n{\n    public static string Value() => \"symA-0001\";\n}\n");
        File.WriteAllText(Path.Combine(root, "shared", "SymB.cs"),
            "namespace Sym;\n\npublic static class SymTarget\n{\n    public static string Value() => \"symB-0001\";\n}\n");
        File.WriteAllText(Path.Combine(outside, "symdata.txt"), "symdata-0001\n");
        File.WriteAllText(Path.Combine(outside, "symdir_target", "d.txt"), "symdir-0001\n");

        // Файл с именем, чувствительным к регистру, для переименований только по регистру.
        File.WriteAllText(Path.Combine(root, "Core", "CaseItem.cs"),
            "namespace Core;\n\npublic static class CaseItem\n{\n    public static string FilePath([System.Runtime.CompilerServices.CallerFilePath] string p = \"\") => p;\n}\n");
        File.WriteAllText(Path.Combine(root, "Data", "case.json"), "{ \"case\": \"lower-0001\" }\n");

        // Файл для проверки .editorconfig (предупреждения CS0168 и CS0219, которые .editorconfig может менять).
        File.WriteAllText(Path.Combine(root, "Core", "Diag.cs"),
            "namespace Core;\n\npublic static class Diag\n{\n    public static int Run()\n    {\n        int unused;\n        int assigned = 1;\n        return 42;\n    }\n}\n");

        // Символические ссылки в проектах (создаём через относительные цели, чтобы работали и в копиях).
        var symCs = Path.Combine(root, "Core", "SymLink.cs");
        if (File.Exists(symCs) || new FileInfo(symCs).LinkTarget is not null)
            File.Delete(symCs);
        File.CreateSymbolicLink(symCs, "../shared/SymA.cs");

        var symData = Path.Combine(root, "Data", "symdata.txt");
        if (File.Exists(symData) || new FileInfo(symData).LinkTarget is not null)
            File.Delete(symData);
        File.CreateSymbolicLink(symData, Path.Combine(outside, "symdata.txt"));

        var symDir = Path.Combine(root, "Data", "symdir");
        if (Directory.Exists(symDir) || new DirectoryInfo(symDir).LinkTarget is not null)
            Host.Delete(symDir);
        Directory.CreateSymbolicLink(symDir, Path.Combine(outside, "symdir_target"));

        // Подключаем связанные файлы, внешние ресурсы и метаданные ZooAbove в Core.csproj и Data.csproj.
        var corePath = Path.Combine(root, "Core", "Core.csproj");
        var core = File.ReadAllText(corePath);
        var relOutside = Path.GetRelativePath(Path.Combine(root, "Core"), Path.Combine(outside, "OutsideLinked.cs")).Replace('\\', '/');
        var relExt = Path.GetRelativePath(Path.Combine(root, "Core"), Path.Combine(outside, "ext.txt")).Replace('\\', '/');
        core = core.Replace("</Project>", $"""
              <ItemGroup>
                <Compile Include="../shared/SharedLinked.cs" Link="SharedLinked.cs" />
                <Compile Include="{relOutside}" Link="OutsideLinked.cs" />
                <None Include="{relExt}" Link="ext.txt" CopyToOutputDirectory="PreserveNewest" />
                <AssemblyMetadata Include="ZooAbove" Value="$(ZooAbove)" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(corePath, core);

        var dataPath = Path.Combine(root, "Data", "Data.csproj");
        var data = File.ReadAllText(dataPath);
        data = data.Replace("</Project>", """
              <ItemGroup>
                <None Update="case.json" CopyToOutputDirectory="PreserveNewest" />
                <None Update="symdata.txt" CopyToOutputDirectory="PreserveNewest" />
                <Content Include="symdir/**" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(dataPath, data);

        // Добавляем импорт вышележащего Directory.Build.props и чтение переменных окружения.
        var propsPath = Path.Combine(root, "Directory.Build.props");
        var props = File.ReadAllText(propsPath);
        props = props.Replace("</PropertyGroup>", """
                <DefineConstants Condition="'$(ZOO_FLAG)' == 'alt'">$(DefineConstants);ZOO_ALT</DefineConstants>
                <DefineConstants Condition="'$(TERM)' == 'zoo-loud'">$(DefineConstants);TERM_LOUD</DefineConstants>
              </PropertyGroup>
            """);
        props = props.Replace("<Project>", """
            <Project>
              <PropertyGroup>
                <_ZooParentProps>$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))</_ZooParentProps>
              </PropertyGroup>
              <Import Project="$(_ZooParentProps)" Condition="'$(_ZooParentProps)' != ''" />
            """);
        File.WriteAllText(propsPath, props);

        var wordPath = Path.Combine(root, "Core", "WordEnv.cs");
        File.WriteAllText(wordPath, """
            namespace Core;

            public static class WordEnv
            {
                public static string Flag =>
            #if ZOO_ALT
                    "alt";
            #else
                    "default";
            #endif
                public static string TermFlag =>
            #if TERM_LOUD
                    "term-loud";
            #else
                    "term-plain";
            #endif
                public static string FixedSameLen => "word-0001";
                public static string Linked => Shared.SharedLinked.Value() + "|" + Outside.OutsideLinked.Value() + "|" + Sym.SymTarget.Value();
            }
            """);

        // Базовый .editorconfig (CS0168 как предупреждение).
        File.WriteAllText(Path.Combine(root, ".editorconfig"),
            "root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = warning\n");

        // Ставим global.json с конкретной версией и latestPatch.
        File.WriteAllText(Path.Combine(root, "global.json"),
            $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "latestPatch" } }""" + "\n");
    }

    public void RecordInitialCommit()
    {
        var head = Git("rev-parse", "HEAD").Trim();
        if (head.Length > 0 && !_commits.Contains(head))
            _commits.Add(head);
    }

    public string Next()
    {
        _number++;
        // Примерно 35% правок отдаём базовому набору Edits.cs, остальные 65% — новым видам.
        if (_random.Next(100) < 35)
            return _base.Next();

        var all = new (int Weight, Func<string> Make)[]
        {
            // Файлы проекта
            (4, EditCsprojProperty),
            (3, ToggleCsprojItem),
            (2, EditSolutionComment),

            // Directory.Build.props / targets выше и ниже проекта
            (4, EditPropsBelow),
            (3, TogglePropsAbove),
            (2, EditTargetsBelow),

            // .editorconfig (в корне, в проекте, выше репозитория)
            (4, EditRootEditorConfig),
            (3, EditProjectEditorConfig),
            (2, ToggleEditorConfigAbove),

            // global.json
            (3, EditGlobalJson),

            // Ресурсы (.resx, переводы, добавление/удаление)
            (3, EditResxKey),
            (_skipKnown ? 0 : 2, ToggleFrenchResx),

            // Связанные файлы вне проекта и вне корня worktree
            (4, EditInternalLinked),
            (4, EditExternalLinked),
            (_skipKnown ? 0 : 3, EditExternalLinkedSameLenSameTime),
            (2, EditExternalCopiedFile),

            // Символические ссылки
            (_skipKnown ? 0 : 3, RetargetSourceSymlink),
            (3, EditSymlinkTargetFile),
            (_skipKnown ? 0 : 2, EditExternalSymDataSameLenSameTime),
            (2, ToggleBrokenSymlink),

            // Время файлов без смены содержимого и смена содержимого без смены длины/времени
            (3, TouchWithoutContentChange),
            (3, BackdateWithoutContentChange),
            (3, EditSameLenSameTimeInternal),
            (3, TouchOutputWithoutChange),

            // Исчезновение файлов
            (2, ToggleOptionalFile),
            (2, DeleteRandomOutput),

            // Переименования только по регистру
            (4, RenameCaseOnlySource),
            (3, RenameCaseOnlyData),

            // Git checkout на другой коммит и обратно
            (4, CommitAndMaybeSwitch),
            (3, CheckoutAnotherCommitAndBack),

            // Переменные окружения (обычные и из Volatile)
            (3, ToggleNormalEnvVar),
            (_skipKnown ? 0 : 3, ToggleVolatileEnvVar),

            // TargetFramework
            (3, ToggleTargetFramework),

            // Версия пакета вверх и вниз
            (3, CyclePackageVersion),
        };

        var total = all.Sum(x => x.Weight);
        var place = _random.Next(total);
        foreach (var (weight, make) in all)
        {
            if ((place -= weight) < 0)
                return make();
        }
        throw new InvalidOperationException();
    }

    private string Tag4() => (_number % 9999).ToString("D4");

    private string EditCsprojProperty()
    {
        var path = At("App/App.csproj");
        var text = File.ReadAllText(path);
        var tag = $"t{Tag4()}";
        if (Regex.IsMatch(text, @"<AssemblyTitle>[^<]*</AssemblyTitle>"))
            text = Regex.Replace(text, @"<AssemblyTitle>[^<]*</AssemblyTitle>", $"<AssemblyTitle>{tag}</AssemblyTitle>");
        else
            text = text.Replace("<OutputType>Exe</OutputType>", $"<OutputType>Exe</OutputType><AssemblyTitle>{tag}</AssemblyTitle>");
        File.WriteAllText(path, text);
        return $"csproj AssemblyTitle -> {tag}";
    }

    private string ToggleCsprojItem()
    {
        var path = At("Data/Data.csproj");
        var text = File.ReadAllText(path);
        const string marker = "<!-- extra-prop -->";
        var extra = $"{marker}<PropertyGroup><Description>d{Tag4()}</Description></PropertyGroup>";
        if (text.Contains(marker, StringComparison.Ordinal))
        {
            text = Regex.Replace(text, @"<!-- extra-prop --><PropertyGroup><Description>[^<]*</Description></PropertyGroup>", "");
            File.WriteAllText(path, text);
            return "csproj removed Description PropertyGroup";
        }
        text = text.Replace("</Project>", $"  {extra}\n</Project>");
        File.WriteAllText(path, text);
        return "csproj added Description PropertyGroup";
    }

    private string EditSolutionComment()
    {
        var path = At(Zoo.Solution);
        var text = File.ReadAllText(path);
        text = Regex.Replace(text, @"<!--[^>]*-->\s*", "");
        text = $"<!-- sln {_number} -->\n" + text;
        File.WriteAllText(path, text);
        return $"slnx comment {_number}";
    }

    private string EditPropsBelow()
    {
        var path = At("Core/Directory.Build.props");
        if (File.Exists(path) && _random.Next(3) == 0)
        {
            File.Delete(path);
            return "deleted Core/Directory.Build.props";
        }
        var define = _random.Next(2) == 0 ? "CORE_A" : "CORE_B";
        File.WriteAllText(path, $"""
            <Project>
              <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />
              <PropertyGroup>
                <DefineConstants>$(DefineConstants);{define}</DefineConstants>
                <Description>core-{Tag4()}</Description>
              </PropertyGroup>
            </Project>
            """);
        return $"wrote Core/Directory.Build.props ({define})";
    }

    private string TogglePropsAbove()
    {
        var path = Path.Combine(_parent, "Directory.Build.props");
        if (File.Exists(path) && _random.Next(2) == 0)
        {
            File.Delete(path);
            return "deleted parent/Directory.Build.props";
        }
        var val = $"abov{Tag4()}";
        File.WriteAllText(path, $"<Project><PropertyGroup><ZooAbove>{val}</ZooAbove></PropertyGroup></Project>\n");
        return $"wrote parent/Directory.Build.props ({val})";
    }

    private string EditTargetsBelow()
    {
        var path = At("Core/Directory.Build.targets");
        if (File.Exists(path) && _random.Next(2) == 0)
        {
            File.Delete(path);
            return "deleted Core/Directory.Build.targets";
        }
        var val = $"tgt{Tag4()}";
        File.WriteAllText(path, $"""
            <Project>
              <Target Name="WriteZooTgt" AfterTargets="Build">
                <WriteLinesToFile File="$(OutDir)zoo-tgt.txt" Lines="{val}" Overwrite="true" />
              </Target>
            </Project>
            """);
        return $"wrote Core/Directory.Build.targets ({val})";
    }

    private string EditRootEditorConfig()
    {
        var path = At(".editorconfig");
        var sev = Pick(["warning", "none", "suggestion"]);
        File.WriteAllText(path, $"root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = {sev}\n# {_number}\n");
        return $".editorconfig CS0168={sev}";
    }

    private string EditProjectEditorConfig()
    {
        var path = At("Core/.editorconfig");
        if (File.Exists(path) && _random.Next(3) == 0)
        {
            File.Delete(path);
            return "deleted Core/.editorconfig";
        }
        var sev = Pick(["warning", "none", "suggestion"]);
        File.WriteAllText(path, $"[*.cs]\ndotnet_diagnostic.CS0168.severity = {sev}\n# {_number}\n");
        return $"Core/.editorconfig CS0168={sev}";
    }

    private string ToggleEditorConfigAbove()
    {
        var path = Path.Combine(_parent, ".editorconfig");
        if (File.Exists(path) && _random.Next(2) == 0)
        {
            File.Delete(path);
            return "deleted parent/.editorconfig";
        }
        var sev = Pick(["warning", "none"]);
        File.WriteAllText(path, $"[*.cs]\ndotnet_diagnostic.CS0219.severity = {sev}\n# {_number}\n");
        return $"parent/.editorconfig CS0219={sev}";
    }

    private string EditGlobalJson()
    {
        var path = At("global.json");
        var roll = Pick(["latestPatch", "latestFeature", "disable"]);
        File.WriteAllText(path, $$"""{ "sdk": { "version": "{{Sdk}}", "rollForward": "{{roll}}" } }""" + "\n");
        return $"global.json rollForward={roll}";
    }

    private string EditResxKey()
    {
        var path = At("Core/Strings.resx");
        var xml = Zoo.Resx("Hello", $"Hello {_number}").Replace("</root>", $"  <data name=\"Extra\" xml:space=\"preserve\"><value>E{_number}</value></data>\n</root>");
        File.WriteAllText(path, xml);
        return $"Strings.resx Extra=E{_number}";
    }

    private string ToggleFrenchResx()
    {
        var path = At("Core/Strings.fr.resx");
        if (File.Exists(path))
        {
            File.Delete(path);
            return "deleted Core/Strings.fr.resx";
        }
        File.WriteAllText(path, Zoo.Resx("Hello", $"Bonjour {_number}"));
        return $"added Core/Strings.fr.resx";
    }

    private string EditInternalLinked()
    {
        var path = Path.Combine(_shared, "SharedLinked.cs");
        File.WriteAllText(path, $"namespace Shared;\n\npublic static class SharedLinked\n{{\n    public static string Value() => \"shared-{Tag4()}\";\n}}\n");
        return $"edited shared/SharedLinked.cs -> {Tag4()}";
    }

    private string EditExternalLinked()
    {
        var path = Path.Combine(_outside, "OutsideLinked.cs");
        File.WriteAllText(path, $"namespace Outside;\n\npublic static class OutsideLinked\n{{\n    public static string Value() => \"outside-{Tag4()}\";\n}}\n");
        return $"edited outside/OutsideLinked.cs -> {Tag4()}";
    }

    private string EditExternalLinkedSameLenSameTime()
    {
        var path = Path.Combine(_outside, "OutsideLinked.cs");
        if (!File.Exists(path))
            return "nothing";
        var oldTime = File.GetLastWriteTimeUtc(path);
        var text = $"namespace Outside;\n\npublic static class OutsideLinked\n{{\n    public static string Value() => \"outside-{Tag4()}\";\n}}\n";
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, oldTime);
        return $"edited outside/OutsideLinked.cs (same len & mtime) -> {Tag4()}";
    }

    private string EditExternalCopiedFile()
    {
        var path = Path.Combine(_outside, "ext.txt");
        var oldTime = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, $"ext-{Tag4()}\n");
        if (!_skipKnown && _random.Next(2) == 0)
            File.SetLastWriteTimeUtc(path, oldTime);
        return $"edited outside/ext.txt -> {Tag4()}";
    }

    private string RetargetSourceSymlink()
    {
        var link = At("Core/SymLink.cs");
        var current = new FileInfo(link).LinkTarget;
        var next = current == "../shared/SymA.cs" ? "../shared/SymB.cs" : "../shared/SymA.cs";
        File.Delete(link);
        File.CreateSymbolicLink(link, next);
        return $"retargeted Core/SymLink.cs -> {next}";
    }

    private string EditSymlinkTargetFile()
    {
        var name = Pick(["SymA.cs", "SymB.cs"]);
        var path = Path.Combine(_shared, name);
        File.WriteAllText(path, $"namespace Sym;\n\npublic static class SymTarget\n{{\n    public static string Value() => \"{(name == "SymA.cs" ? "symA" : "symB")}-{Tag4()}\";\n}}\n");
        return $"edited shared/{name} -> {Tag4()}";
    }

    private string EditExternalSymDataSameLenSameTime()
    {
        var path = Path.Combine(_outside, "symdata.txt");
        var oldTime = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, $"symdata-{Tag4()}\n");
        File.SetLastWriteTimeUtc(path, oldTime);
        return $"edited outside/symdata.txt (same len & mtime) -> {Tag4()}";
    }

    private string ToggleBrokenSymlink()
    {
        var link = At("Core/broken.txt");
        if (new FileInfo(link).LinkTarget is not null)
        {
            File.Delete(link);
            return "deleted broken symlink Core/broken.txt";
        }
        File.CreateSymbolicLink(link, "does-not-exist-target.txt");
        return "created broken symlink Core/broken.txt";
    }

    private string TouchWithoutContentChange()
    {
        var path = Pick(Sources());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        return $"touched (no content change) {Path.GetRelativePath(_root, path)}";
    }

    private string BackdateWithoutContentChange()
    {
        var path = Pick([At("Core/Entity.cs"), At("Data/seed.json"), At("Directory.Build.props"), At(".editorconfig")]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-2));
        return $"backdated (no content change) {Path.GetRelativePath(_root, path)}";
    }

    private string EditSameLenSameTimeInternal()
    {
        var path = At("Core/WordEnv.cs");
        var oldTime = File.GetLastWriteTimeUtc(path);
        var text = File.ReadAllText(path);
        text = Regex.Replace(text, @"word-\d{4}", $"word-{Tag4()}");
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, oldTime);
        return $"edited Core/WordEnv.cs (same len & mtime) -> {Tag4()}";
    }

    private string TouchOutputWithoutChange()
    {
        var outputs = Directory.GetFiles(_root, "*.dll", SearchOption.AllDirectories)
            .Where(Generated)
            .ToArray();
        if (outputs.Length == 0)
            return "nothing";
        var path = Pick(outputs);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        return $"touched output {Path.GetRelativePath(_root, path)}";
    }

    private string ToggleOptionalFile()
    {
        var path = At("Core/Optional.cs");
        if (File.Exists(path))
        {
            File.Delete(path);
            return "deleted Core/Optional.cs";
        }
        File.WriteAllText(path, $"namespace Core;\n\npublic static class Optional {{ public const int V = {_number}; }}\n");
        return $"created Core/Optional.cs V={_number}";
    }

    private string DeleteRandomOutput()
    {
        var outputs = Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(p => Generated(p) && Path.GetExtension(p) is ".dll" or ".pdb" or ".xml" or ".json")
            .ToArray();
        if (outputs.Length == 0)
            return "nothing";
        var path = Pick(outputs);
        File.Delete(path);
        return $"deleted output {Path.GetRelativePath(_root, path)}";
    }

    private string RenameCaseOnlySource()
    {
        var candidates = new[] { "Core/CaseItem.cs", "Core/caseitem.cs", "Core/CASEITEM.cs" };
        var existing = candidates.FirstOrDefault(c => File.Exists(At(c)));
        if (existing is null)
            return "nothing";
        var next = Pick(candidates.Where(c => c != existing).ToArray());
        // На Linux переименование через промежуточное имя безопасно для всех ФС.
        var temp = At($"Core/.tmp-case-{_number}.cs");
        File.Move(At(existing), temp);
        File.Move(temp, At(next));
        return $"case-rename {existing} -> {next}";
    }

    private string RenameCaseOnlyData()
    {
        var candidates = new[] { "Data/case.json", "Data/Case.json" };
        var existing = candidates.FirstOrDefault(c => File.Exists(At(c)));
        if (existing is null)
            return "nothing";
        var next = existing == candidates[0] ? candidates[1] : candidates[0];
        var temp = At($"Data/.tmp-case-{_number}.json");
        File.Move(At(existing), temp);
        File.Move(temp, At(next));
        return $"case-rename {existing} -> {next}";
    }

    private string CommitAndMaybeSwitch()
    {
        Git("add", "-A", "--", ".", ":!plugins", ":!*/plugins");
        Git("commit", "-q", "--allow-empty", "-m", $"ext-{_number}");
        var head = Git("rev-parse", "HEAD").Trim();
        if (head.Length > 0 && !_commits.Contains(head))
            _commits.Add(head);
        return $"git commit {_number} ({(head.Length >= 8 ? head[..8] : head)})";
    }

    private string CheckoutAnotherCommitAndBack()
    {
        if (_commits.Count < 2)
            return CommitAndMaybeSwitch();
        _commitIndex = (_commitIndex + 1) % _commits.Count;
        var target = _commits[_commitIndex];
        Git("checkout", "-q", "--force", target);
        return $"git checkout {(target.Length >= 8 ? target[..8] : target)}";
    }

    private string ToggleNormalEnvVar()
    {
        var next = Env.GetValueOrDefault("ZOO_FLAG") == "alt" ? "plain" : "alt";
        Env["ZOO_FLAG"] = next;
        return $"env ZOO_FLAG={next}";
    }

    private string ToggleVolatileEnvVar()
    {
        var next = Env.GetValueOrDefault("TERM") == "zoo-loud" ? "xterm" : "zoo-loud";
        Env["TERM"] = next;
        return $"env TERM={next} (volatile)";
    }

    private string ToggleTargetFramework()
    {
        if (Sdk.StartsWith("11.", StringComparison.Ordinal))
        {
            var path = At("Core/Core.csproj");
            var text = File.ReadAllText(path);
            if (text.Contains("<TargetFrameworks>", StringComparison.Ordinal))
            {
                text = Regex.Replace(text, @"<TargetFrameworks>[^<]*</TargetFrameworks>", "<TargetFramework>net11.0</TargetFramework>");
                File.WriteAllText(path, text);
                return "Core TFM -> net11.0";
            }
            text = Regex.Replace(text, @"<TargetFramework>[^<]*</TargetFramework>", "<TargetFrameworks>net10.0;net11.0</TargetFrameworks>");
            File.WriteAllText(path, text);
            return "Core TFM -> net10.0;net11.0";
        }
        // На SDK 10.0.404 доступен net10.0 и netstandard2.0 (net11.0 требует SDK 11).
        var dataPath = At("Data/Data.csproj");
        var dataText = File.ReadAllText(dataPath);
        if (dataText.Contains("<TargetFrameworks>", StringComparison.Ordinal))
        {
            dataText = Regex.Replace(dataText, @"<TargetFrameworks>[^<]*</TargetFrameworks>", "<TargetFramework>net10.0</TargetFramework>");
            File.WriteAllText(dataPath, dataText);
            return "Data TFM -> net10.0";
        }
        dataText = Regex.Replace(dataText, @"<TargetFramework>[^<]*</TargetFramework>", "<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>");
        File.WriteAllText(dataPath, dataText);
        return "Data TFM -> net10.0;netstandard2.0";
    }

    private string CyclePackageVersion()
    {
        var path = At("Directory.Packages.props");
        var text = File.ReadAllText(path);
        string[] versions = ["13.0.2", "13.0.3", "13.0.4"];
        var match = Regex.Match(text, @"Newtonsoft\.Json"" Version=""([^""]+)""");
        if (!match.Success)
            return "nothing";
        var current = match.Groups[1].Value;
        var idx = Array.IndexOf(versions, current);
        var next = versions[(idx + 1) % versions.Length];
        text = text.Replace($"Newtonsoft.Json\" Version=\"{current}\"", $"Newtonsoft.Json\" Version=\"{next}\"");
        File.WriteAllText(path, text);
        return $"Newtonsoft.Json {current} -> {next}";
    }
}
