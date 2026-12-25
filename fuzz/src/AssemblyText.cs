using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Fuzz;

/// <summary>Ссылочная сборка в виде строк: чем отличаются две, видно без сторонних программ.</summary>
internal static class AssemblyText
{
    private static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.CSharpErrorMessageFormat
        .WithMemberOptions((SymbolDisplayMemberOptions)0xFF).WithParameterOptions((SymbolDisplayParameterOptions)0xFF)
        .WithMiscellaneousOptions(SymbolDisplayFormat.CSharpErrorMessageFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>Строки, которые есть только в первой сборке, и строки, которые есть только во второй.</summary>
    public static (string[] First, string[] Second) Compare(string first, string second)
    {
        var (a, b) = (Read(first), Read(second));
        return ([.. a.Except(b)], [.. b.Except(a)]);
    }

    private static HashSet<string> Read(string path)
    {
        // Файл в хранилище может исчезнуть вместе с кэшем, поэтому он читается целиком.
        var reference = MetadataReference.CreateFromImage(File.ReadAllBytes(path));
        var compilation = CSharpCompilation.Create("read", references: [reference], options: new(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All));
        var lines = new HashSet<string>(StringComparer.Ordinal);
        if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
            return lines;
        lines.Add("сборка " + assembly.Identity);
        lines.UnionWith(assembly.Modules.SelectMany(m => m.ReferencedAssemblies).Select(r => "ссылается на " + r));
        Attributes("сборка", assembly);
        foreach (var module in assembly.Modules)
            Attributes("модуль", module);
        Visit(assembly.GlobalNamespace);
        return lines;

        void Visit(INamespaceOrTypeSymbol container)
        {
            var order = 0;
            foreach (var member in container.GetMembers())
            {
                if (member is INamespaceSymbol space)
                {
                    Visit(space);
                    continue;
                }
                var name = $"{member.DeclaredAccessibility} {member.ToDisplayString(Format)}";
                // Порядок членов виден зависимым в текстах ошибок, порядок типов нет.
                lines.Add(member is INamedTypeSymbol type
                    ? $"{name} : {string.Join(", ", new[] { type.BaseType }.Concat(type.Interfaces).Select(t => t?.ToDisplayString(Format)))}"
                    : $"{container.ToDisplayString(Format)} {order++}: {name}");
                Attributes(name, member);
                if (member is IMethodSymbol method)
                {
                    foreach (var parameter in method.Parameters)
                        Attributes($"{name}, {parameter.Name}", parameter);
                }
                if (member is INamedTypeSymbol nested)
                    Visit(nested);
            }
        }

        void Attributes(string owner, ISymbol symbol) => lines.UnionWith(symbol.GetAttributes().Select(a => $"{owner}: [{a}]"));
    }
}
