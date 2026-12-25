using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Symbol = Microsoft.CodeAnalysis.CSharp.Symbol;

namespace Sfah.Reuse;

/// <summary>Обращения к полю и файл, где оно объявлено.</summary>
internal readonly record struct FieldAccess(bool Read, bool Written, SyntaxTree? Owner)
{
    public FieldAccess With(FieldAccess other) => new(Read || other.Read, Written || other.Written, Owner ?? other.Owner);
}

/// <summary>Что прочитали тела типов, объявленных в одном файле.</summary>
internal sealed class FileTrace
{
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>Типы, у которых прочитан весь список членов.</summary>
    public HashSet<string> Enumerated { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, FieldAccess> Fields { get; } = new(StringComparer.Ordinal);

    public void AddFields(FileTrace trace)
    {
        foreach (var (key, access) in trace.Fields)
            Fields[key] = Fields.GetValueOrDefault(key).With(access);
    }

    public void Add(CheckTrace.TypeTrace trace)
    {
        Names.UnionWith(trace.Names);
        Enumerated.UnionWith(trace.Enumerated.Select(Key));
        foreach (var (field, (read, written)) in trace.Fields)
        {
            var key = Key(field);
            var owner = field.ContainingType.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree;
            Fields[key] = Fields.GetValueOrDefault(key).With(new FieldAccess(read, written, owner));
        }
    }

    /// <summary>Имя, одинаковое для одного символа во всех компиляциях проекта.</summary>
    public static string Key(Symbol symbol)
    {
        var type = symbol as NamedTypeSymbol ?? symbol.ContainingType;
        while (type?.ContainingType is { } outer)
            type = outer;
        var id = symbol.OriginalDefinition.GetDocumentationCommentId() ?? symbol.OriginalDefinition.ToDisplayString();
        return type?.AssociatedFileIdentifier is { } file ? id + "|" + file.DisplayFilePath : id;
    }

    public static ImmutableDictionary<SyntaxTree, FileTrace> ByFile(CheckTrace trace)
    {
        var files = ImmutableDictionary.CreateBuilder<SyntaxTree, FileTrace>();
        foreach (var type in trace.Types)
        {
            if (type.Tree is null)
                continue;
            if (!files.TryGetValue(type.Tree, out var file))
                files[type.Tree] = file = new FileTrace();
            file.Add(type);
        }
        return files.ToImmutable();
    }
}
