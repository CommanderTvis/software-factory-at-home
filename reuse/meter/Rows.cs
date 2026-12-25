using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Reuse.Meter;

/// <summary>Строки таблицы целей: чем worktree отличается от корня.</summary>
internal static class Rows
{
    public static readonly string[] All =
        ["body", "api", "nowarn", "optimize", "define-unused", "define-used", "dependency", "langversion", "nullable", "unsafe", "checked", "framework"];

    /// <summary>
    /// Как изменённую компиляцию строит воркер сегодня. Правка — замена дерева в базе. Другой параметр проекта — другой ключ:
    /// зелёные деревья остаются, пока совпадают параметры разбора, метаданные остаются всегда.
    /// </summary>
    public static CSharpCompilation Today(string row, Corpus corpus, CSharpCompilation known)
    {
        var options = Change(row, corpus, known);
        if (row is "body" or "api")
            return Replace(known, Edited(row, known));
        var trees = options.Parse.Equals(corpus.ParseOptions)
            ? [.. known.SyntaxTrees.Select(tree => tree.WithFilePath("\0sfah").WithFilePath(tree.FilePath))]
            : corpus.Parse(options.Parse);
        return CSharpCompilation.Create(known.AssemblyName, trees, options.References, options.Compilation);
    }

    /// <summary>То же отличие, проверенное по корню.</summary>
    public static ProjectCheck Reuse(string row, Corpus corpus, RootCheck root, string? file = null)
    {
        var (parse, options, references) = Change(row, corpus, root.Compilation);
        var files = corpus.Files;
        if (row is "body" or "api")
        {
            var (old, edited) = Edited(row, root.Compilation, file);
            files = [.. files.Select(file => file.Path == old.FilePath ? (file.Path, edited.GetText()) : file)];
        }
        return root.Check(files, parse, options, references);
    }

    public static CSharpCompilation Replace(CSharpCompilation known, (SyntaxTree Old, SyntaxTree New) edit) =>
        known.ReplaceSyntaxTree(edit.Old, edit.New);

    public static (SyntaxTree Old, SyntaxTree New) Edited(string row, CSharpCompilation known, string? file = null)
    {
        var tree = file is null ? Edits.Typical(known) : known.SyntaxTrees.First(t => Path.GetFileName(t.FilePath) == file);
        return (tree, row == "body" ? Edits.ChangeBody(tree) : Edits.ChangeSignature(tree));
    }

    public static (CSharpParseOptions Parse, CSharpCompilationOptions Compilation, ImmutableArray<MetadataReference> References) Change(
        string row, Corpus corpus, CSharpCompilation known)
    {
        var parse = corpus.ParseOptions;
        var compilation = known.Options;
        var references = known.ExternalReferences;
        switch (row)
        {
            case "body" or "api":
                break;
            case "nowarn":
                compilation = compilation.WithSpecificDiagnosticOptions(compilation.SpecificDiagnosticOptions.SetItem("CS0618", ReportDiagnostic.Suppress));
                break;
            case "optimize":
                compilation = compilation.WithOptimizationLevel(1 - compilation.OptimizationLevel);
                break;
            case "define-unused":
                parse = parse.WithPreprocessorSymbols(ImmutableArray.CreateRange<string>([.. parse.PreprocessorSymbols, "SFAH_PROBE"]));
                break;
            case "define-used":
                parse = parse.WithPreprocessorSymbols(ImmutableArray.CreateRange<string>([.. parse.PreprocessorSymbols, "DEBUG"]));
                break;
            case "dependency":
                references = [.. references.Select(r => ChangeDependency(corpus, r))];
                break;
            case "langversion":
                parse = parse.WithLanguageVersion(parse.LanguageVersion == LanguageVersion.CSharp14 ? LanguageVersion.Preview : LanguageVersion.CSharp14);
                break;
            case "nullable":
                compilation = compilation.WithNullableContextOptions(
                    compilation.NullableContextOptions == NullableContextOptions.Enable ? NullableContextOptions.Annotations : NullableContextOptions.Enable);
                break;
            case "unsafe":
                compilation = compilation.WithAllowUnsafe(!compilation.AllowUnsafe);
                break;
            case "checked":
                compilation = compilation.WithOverflowChecks(!compilation.CheckOverflow);
                break;
            case "framework":
                parse = parse.WithPreprocessorSymbols(ImmutableArray.CreateRange<string>([.. parse.PreprocessorSymbols, "NET11_0", "NET11_0_OR_GREATER"]));
                references = [.. references.Select(r => ChangeFramework(corpus, r))];
                break;
            default:
                throw new ArgumentException($"нет такой строки: {row}");
        }
        return (parse, compilation, references);
    }

    private static MetadataReference ChangeDependency(Corpus corpus, MetadataReference reference) =>
        Path.GetFileName(reference.Display) == Path.GetFileName(corpus.Next ?? throw new ArgumentException("не задан --next"))
            ? corpus.Reference(corpus.Next, reference.Properties)
            : reference;

    /// <summary>Те же сборки фреймворка из ссылочного пакета следующей версии.</summary>
    private static MetadataReference ChangeFramework(Corpus corpus, MetadataReference reference)
    {
        var pack = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", "packs/Microsoft.NETCore.App.Ref");
        var next = Directory.GetDirectories(pack, "11.*").Select(d => Path.Combine(d, "ref/net11.0", Path.GetFileName(reference.Display!))).FirstOrDefault(File.Exists);
        return next is null || !reference.Display!.Contains("App.Ref", StringComparison.OrdinalIgnoreCase) ? reference : corpus.Reference(next, reference.Properties);
    }
}
