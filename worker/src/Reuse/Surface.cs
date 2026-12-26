using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Symbol = Microsoft.CodeAnalysis.CSharp.Symbol;

namespace Sfah.Reuse;

/// <summary>
/// Разница двух наборов типов, какой её видят остальные файлы. Набор — типы изменённых файлов или типы двух версий зависимости.
/// </summary>
internal sealed class Surface
{
    /// <summary>Имена, по которым нужно искать зависимые файлы.</summary>
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>Типы, в которых изменилось хоть что-нибудь.</summary>
    public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);

    /// <summary>Типы, чья разница видна в любом выражении этого типа, даже если тип не назван.</summary>
    public HashSet<string> Broad { get; } = new(StringComparer.Ordinal);

    /// <summary>Типы, от которых мог измениться набор обязанностей наследников, и имена изменившихся членов.</summary>
    public Dictionary<string, HashSet<string>> Inherited { get; } = new(StringComparer.Ordinal);

    /// <summary>Наследников этих типов нужно проверить в любом случае.</summary>
    public HashSet<string> Obliging { get; } = new(StringComparer.Ordinal);

    /// <summary>Появились или исчезли типы верхнего уровня.</summary>
    public bool HasNewNames { get; private set; }

    /// <summary>Изменился тип, который компилятор находит сам, без упоминания в тексте.</summary>
    public bool HasWellKnown { get; private set; }

    /// <summary>У зависимости сменились атрибуты самой сборки: доступ к internal, CLS, Experimental. От них зависит любое обращение к ней.</summary>
    public bool HasAssemblyAttributes { get; private set; }

    /// <summary>Тексты объявлений совпадают вместе с порядком.</summary>
    public bool IsSame { get; private set; } = true;

    public static Surface Compare(IReadOnlyList<NamedTypeSymbol> before, IReadOnlyList<NamedTypeSymbol> after)
    {
        var result = new Surface();
        result.CompareTypes(before, after);
        return result;
    }

    /// <summary>Две версии зависимости. Сборка, которой у одной из сторон нет, добавляет или убирает и пространства имён.</summary>
    public static Surface Compare(AssemblySymbol? before, AssemblySymbol? after)
    {
        var result = Compare(Types(before), Types(after));
        var namespaces = Spaces(before);
        namespaces.SymmetricExceptWith(Spaces(after));
        result.Names.UnionWith(namespaces.Select(name => name[(name.LastIndexOf('.') + 1)..]));
        result.HasAssemblyAttributes = before is not null && after is not null && !Attributes(before).SequenceEqual(Attributes(after), StringComparer.Ordinal);
        return result;

        // Версия, название и настройки сборки на проверку зависимых не влияют, а меняются часто. О расширениях скажут сами типы.
        static IEnumerable<string> Attributes(AssemblySymbol assembly) =>
            assembly.GetAttributes().Concat(assembly.Modules[0].GetAttributes())
                .Where(attribute => attribute.AttributeClass is not { } type || type.Name is not ("ExtensionAttribute" or "DebuggableAttribute" or "TargetFrameworkAttribute")
                    && type.ContainingNamespace?.ToDisplayString() != "System.Reflection")
                .Select(attribute => attribute.ToString() ?? "").Order(StringComparer.Ordinal);

        static List<NamedTypeSymbol> Types(AssemblySymbol? assembly) => assembly is null ? [] : [.. TopLevel(assembly.Modules[0].GlobalNamespace)];

        static HashSet<string> Spaces(AssemblySymbol? assembly) =>
            assembly is null ? new(StringComparer.Ordinal) : Namespaces(assembly.Modules[0].GlobalNamespace).ToHashSet(StringComparer.Ordinal);
    }

    public void Add(Surface other)
    {
        Names.UnionWith(other.Names);
        Changed.UnionWith(other.Changed);
        Broad.UnionWith(other.Broad);
        Obliging.UnionWith(other.Obliging);
        foreach (var (type, names) in other.Inherited)
        {
            if (!Inherited.TryGetValue(type, out var known))
                Inherited[type] = known = new HashSet<string>(StringComparer.Ordinal);
            known.UnionWith(names);
        }
        HasNewNames |= other.HasNewNames;
        HasWellKnown |= other.HasWellKnown;
        HasAssemblyAttributes |= other.HasAssemblyAttributes;
        IsSame &= other.IsSame;
    }

    public static IEnumerable<NamedTypeSymbol> TopLevel(CSharpCompilation compilation) => TopLevel(compilation.SourceModule.GlobalNamespace);

    public static IEnumerable<NamedTypeSymbol> TopLevel(NamespaceSymbol root)
    {
        foreach (var member in root.GetMembersUnordered())
        {
            if (member is NamespaceSymbol inner)
            {
                foreach (var type in TopLevel(inner))
                    yield return type;
            }
            else if (member is NamedTypeSymbol type)
            {
                yield return type;
            }
        }
    }

    public static IEnumerable<string> Namespaces(NamespaceSymbol root) =>
        root.GetMembersUnordered().OfType<NamespaceSymbol>().SelectMany(inner => Namespaces(inner).Prepend(inner.ToDisplayString()));

    public static IEnumerable<SyntaxTree> Files(NamedTypeSymbol type) => type.DeclaringSyntaxReferences.Select(part => part.SyntaxTree).Distinct();

    private void CompareTypes(IReadOnlyList<NamedTypeSymbol> before, IReadOnlyList<NamedTypeSymbol> after)
    {
        var old = Group(before);
        var current = Group(after);
        IsSame &= before.Select(FileTrace.Key).SequenceEqual(after.Select(FileTrace.Key));
        foreach (var (key, types) in old)
        {
            if (!current.TryGetValue(key, out var now) || types.Count != 1 || now.Count != 1)
            {
                foreach (var type in types)
                    AddWhole(type);
                foreach (var type in now ?? [])
                    AddWhole(type);
                continue;
            }
            Compare(types[0], now[0]);
        }
        foreach (var (key, types) in current)
        {
            if (!old.ContainsKey(key))
                types.ForEach(AddWhole);
        }
    }

    private static Dictionary<string, List<NamedTypeSymbol>> Group(IEnumerable<NamedTypeSymbol> types) =>
        types.GroupBy(FileTrace.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

    /// <summary>Тип появился или исчез. Его члены видны без его имени, только если это расширения.</summary>
    private void AddWhole(NamedTypeSymbol type)
    {
        IsSame = false;
        HasNewNames |= type.ContainingType is null;
        NoteWellKnown(type);
        Reuse.Names.AddType(Names, type.Name);
        Changed.Add(FileTrace.Key(type));
        Broad.Add(FileTrace.Key(type));
        if (type.IsStatic || type.IsExtension)
        {
            foreach (var member in type.GetMembersUnordered())
                Names.Add(member.Name);
        }
        foreach (var nested in type.GetTypeMembers())
            AddWhole(nested);
    }

    private void Compare(NamedTypeSymbol before, NamedTypeSymbol after)
    {
        var key = FileTrace.Key(before);
        if (SymbolSignature.OfHeader(before) != SymbolSignature.OfHeader(after))
        {
            IsSame = false;
            NoteWellKnown(before);
            Changed.Add(key);
            Broad.Add(key);
            Obliging.Add(key);
            Reuse.Names.AddType(Names, before.Name);
            // Блок расширений ищут по именам его членов.
            foreach (var member in before.IsExtension ? before.GetMembersUnordered().Concat(after.GetMembersUnordered()) : [])
                Names.Add(member.Name);
        }

        var old = Members(before);
        var current = Members(after);
        if (!old.Select(m => m.Signature).SequenceEqual(current.Select(m => m.Signature), StringComparer.Ordinal))
        {
            var changed = Except(old, current).Concat(Except(current, old)).ToList();
            IsSame = false;
            if (changed.Count > 0)
                Changed.Add(key);
            if (changed.Any(member => s_wellKnownMembers.Contains(member.Name)))
                NoteWellKnown(before);
            foreach (var member in changed)
            {
                Names.Add(member.Name);
                if (member.DeclaredAccessibility == Accessibility.Private)
                    continue;
                if (before.IsInterface || before.IsRecord || after.IsRecord || member.IsAbstract || member.IsVirtual || member.IsOverride)
                    Obliging.Add(key);
                if (!Inherited.TryGetValue(key, out var names))
                    Inherited[key] = names = new HashSet<string>(StringComparer.Ordinal);
                names.Add(member.Name);
            }
        }
        CompareTypes(before.GetTypeMembers(), after.GetTypeMembers());
    }

    private static List<(string Signature, Symbol Member)> Members(NamedTypeSymbol type) =>
        [.. type.GetMembersUnordered().Where(m => m is not NamedTypeSymbol).Select(m => (SymbolSignature.OfMember(m), m))];

    /// <summary>Разность мультимножеств: одинаковых объявлений с ошибкой может быть несколько.</summary>
    private static IEnumerable<Symbol> Except(List<(string Signature, Symbol Member)> from, List<(string Signature, Symbol Member)> other)
    {
        var counts = other.GroupBy(m => m.Signature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var (signature, member) in from)
        {
            if (counts.TryGetValue(signature, out var count) && count > 0)
                counts[signature] = count - 1;
            else
                yield return member;
        }
    }

    /// <summary>Члены, к которым компилятор обращается сам: их изменение может затронуть любой файл.</summary>
    private static readonly HashSet<string> s_wellKnownMembers =
    [
        .. Enumerable.Range(0, (int)WellKnownMember.Count).Select(i => WellKnownMembers.GetDescriptor((WellKnownMember)i).Name),
        .. Enumerable.Range(0, (int)SpecialMember.Count).Select(i => SpecialMembers.GetDescriptor((SpecialMember)i).Name),
    ];

    private void NoteWellKnown(NamedTypeSymbol type)
    {
        while (type.ContainingType is { } outer)
            type = outer;
        var name = type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;
        if (SpecialTypes.GetTypeFromMetadataName(name) != default
            || WellKnownTypes.GetTypeFromMetadataName(name) != WellKnownType.Unknown
            || type.Name == "EmbeddedAttribute")
            HasWellKnown = true;
    }
}

/// <summary>
/// Сравнение двух версий сборки одно на все проекты и worktree, которые на неё ссылаются. Записи состоят из имён и символов не держат.
/// </summary>
internal static class AssemblySurfaces
{
    private const int Capacity = 256;

    private static readonly Dictionary<(string, Guid, Guid), Lazy<Surface>> s_entries = [];
    private static readonly Queue<(string, Guid, Guid)> s_order = [];

    public static Surface Get(string name, PEAssembly? before, PEAssembly? after, Func<Surface> compare)
    {
        var key = (name.ToUpperInvariant(), Version(before), Version(after));
        Lazy<Surface>? entry;
        lock (s_entries)
        {
            if (!s_entries.TryGetValue(key, out entry))
            {
                s_entries[key] = entry = new Lazy<Surface>(compare);
                s_order.Enqueue(key);
                if (s_order.Count > Capacity)
                    s_entries.Remove(s_order.Dequeue());
            }
        }
        try
        {
            return entry.Value;
        }
        catch
        {
            // Lazy запоминает исключение, а оно могло прийти от чужой неудачи.
            lock (s_entries)
            {
                if (s_entries.TryGetValue(key, out var known) && known == entry)
                    s_entries.Remove(key);
            }
            throw;
        }

        static Guid Version(PEAssembly? assembly) => assembly?.ManifestModule.GetModuleVersionIdOrThrow() ?? default;
    }
}

/// <summary>Кто называет тип в своём объявлении. Строится, только когда изменился сам тип, а не отдельный член.</summary>
internal sealed class MentionGraph
{
    private readonly Dictionary<string, List<(NamedTypeSymbol Type, Symbol? Member)>> _users = new(StringComparer.Ordinal);

    public MentionGraph(IEnumerable<NamedTypeSymbol> types)
    {
        foreach (var type in types)
            Add(type);
    }

    private void Add(NamedTypeSymbol type)
    {
        foreach (var mentioned in SymbolSignature.MentionedByHeader(type))
            Add(mentioned, type, member: null);
        foreach (var member in type.GetMembersUnordered())
        {
            if (member is NamedTypeSymbol nested)
            {
                Add(nested);
                continue;
            }
            foreach (var mentioned in SymbolSignature.MentionedByMember(member))
                Add(mentioned, type, member);
        }
    }

    private void Add(string mentioned, NamedTypeSymbol type, Symbol? member)
    {
        if (!_users.TryGetValue(mentioned, out var users))
            _users[mentioned] = users = [];
        users.Add((type, member));
    }

    /// <summary>
    /// Добавляет имена, через которые выражение такого типа может появиться в файле, где тип не назван: члены с этим типом
    /// в сигнатуре, наследники и структуры, где он служит полем, и так далее.
    /// </summary>
    public void Close(Surface surface)
    {
        var pending = new Queue<string>(surface.Broad);
        while (pending.TryDequeue(out var key))
        {
            foreach (var (type, member) in _users.GetValueOrDefault(key) ?? [])
            {
                if (member is not null)
                    surface.Names.Add(member.Name);
                if (member is not null and not MethodSymbol { MethodKind: MethodKind.Constructor })
                    continue;
                Names.AddType(surface.Names, type.Name);
                if (surface.Broad.Add(FileTrace.Key(type)))
                    pending.Enqueue(FileTrace.Key(type));
            }
        }
    }
}
