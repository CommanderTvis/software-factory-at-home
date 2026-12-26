/// <summary>
/// Компиляторы для сравнения: {рабочая папка}/compilers/{SDK}/{вариант}. Каждый — копия bincore из SDK.
///   stock    без изменений
///   patched  Microsoft.CodeAnalysis*.dll собраны scripts/build.cs с патчами
///   clean    то же, но без патчей: отличается от patched только патчами
///   traced   с патчами, и запись CheckTrace включена у каждой компиляции
/// Остальные — патчи с намеренной ошибкой, которую проверка обязана найти.
/// </summary>
internal static class Variants
{
    private const string Sources = "src/roslyn/src/Compilers/CSharp/Portable/";

    /// <summary>Варианты с патчами, в которых изменена одна строка.</summary>
    private static readonly Dictionary<string, (string File, string From, string To)> Edited = new()
    {
        ["traced"] = (Sources + "Compiler/CheckTrace.cs", "internal CheckTrace? CheckTrace { get; set; }", "internal CheckTrace? CheckTrace { get; set; } = new CheckTrace();"),
        // Ошибка в 0002: без наложения слева null, и using ни одного файла не проверяется.
        ["unchecked-usings"] = (Sources + "Symbols/Source/SourceNamespaceSymbol_Completion.cs", "IsShared(declaration.SyntaxReference.SyntaxTree) != true", "IsShared(declaration.SyntaxReference.SyntaxTree) == false"),
        // Ошибка в 0003: манифест с концами строк другой системы. Сообщения компилятора остаются прежними.
        ["windows-manifest"] = ("src/roslyn/src/Compilers/Core/Portable/Compilation/Compilation.cs", ".ReplaceLineEndings()", ".ReplaceLineEndings(\"\\r\\n\")"),
    };

    public static readonly string[] Planted = ["unchecked-usings", "windows-manifest"];

    public static string DirectoryOf(string sdk, string variant) => Work.At("compilers", sdk, variant);

    public static void Prepare(IReadOnlyList<string> sdks)
    {
        var (stamp, key) = (Work.At("compilers", "key"), Work.Key(["roslyn", "scripts/lib/Build.cs", "compat/src/Variants.cs"]));
        if (File.Exists(stamp) && File.ReadAllText(stamp) == key)
            return;
        Host.Delete(Work.At("compilers"));
        Build(Host.Root);
        foreach (var sdk in sdks)
        {
            Assemble(sdk, "stock", null);
            Assemble(sdk, "patched", Host.Root);
        }
        foreach (var variant in Edited.Keys.Prepend("clean"))
        {
            // Вариант собирает та же программа, запущенная в копии дерева с другими исходниками.
            var tree = Work.At("variant");
            Host.Delete(tree);
            foreach (var folder in new[] { "roslyn", "scripts", ".roslyn" })
                Host.Copy(Host.At(folder), Path.Combine(tree, folder));
            foreach (var sdk in sdks)
            {
                var sources = Path.Combine(tree, ".roslyn", sdk);
                if (variant == "clean")
                {
                    Host.Run("git", ["-C", sources, "apply", "-R", .. Directory.GetFiles(Host.At($"roslyn/patches/{sdk}"), "*.patch").OrderDescending(StringComparer.Ordinal)]);
                    continue;
                }
                var (file, from, to) = Edited[variant];
                var text = File.ReadAllText(Path.Combine(sources, file));
                if (text.Split(from).Length != 2)
                    throw new Refusal($"{variant}: в {file} нет ровно одного места «{from}»");
                File.WriteAllText(Path.Combine(sources, file), text.Replace(from, to));
            }
            Build(tree);
            foreach (var sdk in sdks)
                Assemble(sdk, variant, tree);
            Host.Delete(tree);
        }
        File.WriteAllText(stamp, key);
    }

    private static void Build(string tree) => Host.Run("dotnet", ["run", "--file", Path.Combine(tree, "scripts", "build.cs"), "--", "roslyn"], directory: tree);

    private static void Assemble(string sdk, string variant, string? tree)
    {
        var target = DirectoryOf(sdk, variant);
        // Программа работает на том же dotnet, в котором стоят оба SDK.
        var stock = Path.GetFullPath($"../../../sdk/{sdk}/Roslyn/bincore", System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        foreach (var file in Host.Files(stock))
        {
            var copy = Path.Combine(target, Path.GetRelativePath(stock, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            // В SDK 11 одинаковые сборки заменены ссылками, а нужны сами файлы.
            File.Copy(File.ResolveLinkTarget(file, returnFinalTarget: true)?.FullName ?? file, copy);
        }
        if (tree is null)
            return;
        foreach (var name in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
            File.Copy(Path.Combine(tree, "artifacts", "roslyn", sdk, name), Path.Combine(target, name), overwrite: true);
        // Одинаковые сборки означали бы, что патчи или правка в вариант не попали и сравнивать нечего.
        if (variant != "patched" && Files(variant).SequenceEqual(Files("patched")))
            throw new Refusal($"{sdk}: вариант {variant} не отличается от patched");

        IEnumerable<string> Files(string of) => new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" }
            .Select(name => Host.Hash(DirectoryOf(sdk, of), [Path.Combine(DirectoryOf(sdk, of), name)]));
    }
}
