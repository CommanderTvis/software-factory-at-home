using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Reuse;

/// <summary>Закрытые члены Roslyn, ради которых не стоит заводить патч. Если имя сменится, первое же обращение бросит исключение.</summary>
internal static class Hidden
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_needsGeneratedAttributes")]
    public static extern ref int NeededAttributes(CSharpCompilation compilation);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_usesNullableAttributes")]
    public static extern ref bool UsesNullable(CSharpCompilation compilation);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_xmlErrorCode")]
    public static extern ref XmlParseErrorCode XmlError(XmlSyntaxDiagnosticInfo info);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetArgumentsToUse")]
    public static extern object[]? Arguments(DiagnosticInfo info, IFormatProvider? provider);
}
