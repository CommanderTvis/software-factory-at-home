using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Symbol = Microsoft.CodeAnalysis.CSharp.Symbol;

namespace Sfah.Reuse;

/// <summary>
/// Запись всего, что другие файлы могут узнать о типе и его членах. Если записи одинаковы в двух компиляциях, остальные файлы
/// разницы не увидят. Тело метода сюда не входит.
/// </summary>
internal sealed class SymbolSignature
{
    private readonly HashSet<string> _mentioned = new(StringComparer.Ordinal);

    private SymbolSignature()
    {
    }

    public static string OfHeader(NamedTypeSymbol type) => new SymbolSignature().Header(type);

    public static string OfMember(Symbol member) => new SymbolSignature().Member(member);

    /// <summary>Типы, названные в записи. Вложенный тип называет и внешний.</summary>
    public static HashSet<string> MentionedByHeader(NamedTypeSymbol type)
    {
        var signature = new SymbolSignature();
        signature.Header(type);
        return signature._mentioned;
    }

    public static HashSet<string> MentionedByMember(Symbol member)
    {
        var signature = new SymbolSignature();
        signature.Member(member);
        return signature._mentioned;
    }

    /// <summary>Свойства самого типа. От них зависят преобразования, поэтому их изменение видно и там, где тип не назван.</summary>
    private string Header(NamedTypeSymbol type)
    {
        var text = new StringBuilder();
        text.Append(type.TypeKind).Append(' ').Append(type.DeclaredAccessibility).Append(Flags(
            type.IsStatic, type.IsAbstract, type.IsSealed, type.IsReadOnly, type.IsRefLikeType, type.IsRecord, type.IsRecordStruct, type.IsComImport,
            type.HasDeclaredRequiredMembers, type.IsClosed, type.MightContainExtensions, type.IsFileLocal));
        AppendTypeParameters(text, type.TypeParameters);
        if (type.BaseTypeNoUseSiteDiagnostics is { } parent)
            Append(text.Append(':'), parent);
        foreach (var item in type.InterfacesNoUseSiteDiagnostics())
            Append(text.Append(','), item);
        if (type.EnumUnderlyingType is { } underlying)
            Append(text.Append(" enum "), underlying);
        if (type.DelegateInvokeMethod is { } invoke)
            text.Append(" invoke ").Append(Member(invoke));
        if (type.ExtensionParameter is { } receiver)
            AppendParameter(text.Append(" extension "), receiver);
        if (type.TypeKind == TypeKind.Struct)
        {
            // Поля структуры определяют анализ присваиваний и то, управляемый ли это тип.
            text.Append(" managed ").Append(type.ManagedKindNoUseSiteDiagnostics);
            foreach (var field in type.GetMembersUnordered().OfType<FieldSymbol>().Where(f => !f.IsStatic).Select(Member).Order(StringComparer.Ordinal))
                text.Append(" [").Append(field).Append(']');
        }
        foreach (var item in type.GetMembersUnordered().Where(m => IsBroad(m)).Select(Member).Order(StringComparer.Ordinal))
            text.Append(" {").Append(item).Append('}');
        AppendAttributes(text, type.GetAttributes());
        return text.ToString();
    }

    /// <summary>
    /// Члены, которые компилятор ищет, не называя их в тексте: операторы и конструкторы по типам, обязательные члены при создании
    /// объекта, все значения enum в switch.
    /// </summary>
    private static bool IsBroad(Symbol member) => member switch
    {
        MethodSymbol method => method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.Constructor && !method.ContainingType.IsStatic,
        FieldSymbol field => field.IsRequired || field.ContainingType.TypeKind == TypeKind.Enum && field.IsConst,
        PropertySymbol property => property.IsRequired,
        _ => false,
    };

    /// <summary>Член типа вместе с типами, атрибутами и значением константы.</summary>
    private string Member(Symbol member)
    {
        var text = new StringBuilder();
        text.Append(member.Kind).Append(' ').Append(member.DeclaredAccessibility).Append(Flags(
            member.IsStatic, member.IsAbstract, member.IsVirtual, member.IsOverride, member.IsSealed, member.IsExtern, member.IsImplicitlyDeclared)).Append(member.Name);
        switch (member)
        {
            case FieldSymbol field:
                text.Append(Flags(field.IsReadOnly, field.IsVolatile, field.IsConst, field.IsRequired, field.IsFixedSizeBuffer)).Append(field.RefKind).Append(field.FixedSize);
                Append(text, field.TypeWithAnnotations);
                if (field.IsConst)
                    text.Append('=').Append(field.GetConstantValue(ConstantFieldsInProgress.Empty, earlyDecodingWellKnownAttributes: false)?.ToString() ?? "?");
                break;
            case MethodSymbol method:
                AppendMethod(text, method);
                break;
            case PropertySymbol property:
                text.Append(property.RefKind).Append(Flags(property.IsRequired, property.IsIndexer));
                Append(text, property.TypeWithAnnotations);
                AppendParameters(text, property.Parameters);
                AppendExplicit(text, property.ExplicitInterfaceImplementations);
                foreach (var accessor in (ReadOnlySpan<MethodSymbol?>)[property.GetMethod, property.SetMethod])
                {
                    if (accessor is not null)
                        AppendMethod(text.Append(" accessor ").Append(accessor.DeclaredAccessibility), accessor);
                }
                break;
            case EventSymbol @event:
                Append(text.Append(Flags(@event.HasAssociatedField)), @event.TypeWithAnnotations);
                AppendExplicit(text, @event.ExplicitInterfaceImplementations);
                break;
        }
        AppendAttributes(text, member.GetAttributes());
        return text.ToString();
    }

    private void AppendMethod(StringBuilder text, MethodSymbol method)
    {
        // Частичный метод без реализации не вызывается вовсе.
        text.Append(method.MethodKind).Append(method.RefKind).Append(Flags(
            method.IsInitOnly, method.IsAsync, method.IsVararg, method.IsExtensionMethod, method.IsDeclaredReadOnly, method.HidesBaseMethodsByName,
            method is SourceOrdinaryMethodSymbol { IsPartialWithoutImplementation: true })).Append(method.CallingConvention);
        Append(text, method.ReturnTypeWithAnnotations);
        AppendTypeParameters(text, method.TypeParameters);
        AppendParameters(text, method.Parameters);
        AppendExplicit(text, method.ExplicitInterfaceImplementations);
        AppendAttributes(text, method.GetReturnTypeAttributes());
        if (method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet)
            AppendAttributes(text, method.GetAttributes());
    }

    private void AppendExplicit<T>(StringBuilder text, ImmutableArray<T> implemented) where T : Symbol
    {
        foreach (var member in implemented)
        {
            Append(text.Append(" implements "), member.ContainingType);
            text.Append('.').Append(member.Name);
        }
    }

    private void AppendParameters(StringBuilder text, ImmutableArray<ParameterSymbol> parameters)
    {
        text.Append('(');
        foreach (var parameter in parameters)
            AppendParameter(text, parameter);
        text.Append(')');
    }

    private void AppendParameter(StringBuilder text, ParameterSymbol parameter)
    {
        text.Append(parameter.RefKind).Append(Flags(parameter.IsParams, parameter.IsOptional)).Append((int)parameter.EffectiveScope).Append(parameter.Name);
        Append(text, parameter.TypeWithAnnotations);
        if (parameter.HasExplicitDefaultValue)
            text.Append('=').Append(parameter.ExplicitDefaultConstantValue?.ToString());
        AppendAttributes(text, parameter.GetAttributes());
        text.Append(',');
    }

    private void AppendTypeParameters(StringBuilder text, ImmutableArray<TypeParameterSymbol> parameters)
    {
        foreach (var parameter in parameters)
        {
            text.Append('<').Append(parameter.Name).Append(parameter.Variance).Append(Flags(
                parameter.HasConstructorConstraint, parameter.HasReferenceTypeConstraint, parameter.HasValueTypeConstraint, parameter.HasUnmanagedTypeConstraint,
                parameter.HasNotNullConstraint, parameter.AllowsRefLikeType, parameter.ReferenceTypeConstraintIsNullable == true));
            foreach (var constraint in parameter.ConstraintTypesNoUseSiteDiagnostics)
                Append(text.Append(' '), constraint);
            AppendAttributes(text, parameter.GetAttributes());
            text.Append('>');
        }
    }

    private void AppendAttributes(StringBuilder text, ImmutableArray<CSharpAttributeData> attributes)
    {
        foreach (var attribute in attributes)
            text.Append(" @").Append(attribute.HasErrors ? "?" : "").Append(attribute);
    }

    private void Append(StringBuilder text, TypeWithAnnotations type)
    {
        Append(text, type.Type);
        text.Append((int)type.NullableAnnotation);
        foreach (var modifier in type.CustomModifiers)
            text.Append(modifier.IsOptional ? " modopt " : " modreq ").Append(modifier.Modifier);
    }

    /// <summary>Полное имя типа вместе со сборкой: одно и то же имя может значить тип из другой сборки.</summary>
    private void Append(StringBuilder text, TypeSymbol type)
    {
        switch (type)
        {
            case ArrayTypeSymbol array:
                Append(text, array.ElementTypeWithAnnotations);
                text.Append('[').Append(array.Rank).Append(array.IsSZArray ? "" : "*").Append(']');
                break;
            case PointerTypeSymbol pointer:
                Append(text, pointer.PointedAtTypeWithAnnotations);
                text.Append('*');
                break;
            case FunctionPointerTypeSymbol pointer:
                AppendMethod(text.Append("delegate*"), pointer.Signature);
                break;
            case TypeParameterSymbol parameter:
                text.Append(parameter.TypeParameterKind).Append(parameter.Ordinal).Append(parameter.Name);
                break;
            case NamedTypeSymbol named when !named.IsErrorType():
                _mentioned.Add(FileTrace.Key(named.OriginalDefinition));
                if (named.ContainingType is { } outer)
                {
                    Append(text, outer);
                    text.Append('+').Append(named.Name);
                }
                else
                {
                    text.Append(named.ContainingAssembly is SourceAssemblySymbol ? "" : named.ContainingAssembly?.Name).Append("::");
                    text.Append(named.ContainingNamespace?.ToDisplayString()).Append('.').Append(named.Name);
                    if (named.IsFileLocal)
                        text.Append(named.AssociatedFileIdentifier?.DisplayFilePath);
                }
                if (named.IsNativeIntegerWrapperType)
                    text.Append("native");
                foreach (var argument in named.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics)
                    Append(text.Append('`'), argument);
                if (named.IsTupleType && !named.TupleElementNames.IsDefault)
                    text.Append('(').AppendJoin(',', named.TupleElementNames).Append(')');
                break;
            default:
                text.Append(type.TypeKind).Append(type.ToDisplayString());
                break;
        }
    }

    private static string Flags(params ReadOnlySpan<bool> flags)
    {
        Span<char> text = stackalloc char[flags.Length];
        for (var i = 0; i < flags.Length; i++)
            text[i] = flags[i] ? '1' : '0';
        return $"[{text}]";
    }
}
