using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

/// <summary>Сравнивает то, что видят у сборок компилятора анализаторы и генераторы: личность сборки, открытый API, ресурсы.</summary>
internal static partial class PublicApi
{
    [GeneratedRegex(@">d__\d+")]
    private static partial Regex StateMachine();

    private const string Image = "code", Hidden = "internal API";

    // Эти атрибуты на работу не влияют: сведения о владельце, доступ для библиотеки моков, подсказка для поиска ресурсов.
    private static readonly string[] Cosmetic = ["AssemblyCompany", "AssemblyCopyright", "AssemblyMetadata", "DynamicProxyGenAssembly2", "NeutralResourcesLanguage"];

    // Номера лямбд и локальных функций сдвигаются от любой правки.
    private static readonly string[] Generated = ["<>", ">b__", ">g__", ">d__", "<RegexGenerator_g>", "<PrivateImplementationDetails>"];

    public const string Header = "sdk\tassembly\tsection\tchange\tcount\ttext\tok";

    /// <summary>По строке на раздел с числом записей в стоковой сборке и по строке на каждую пропавшую и добавленную запись.</summary>
    public static void Compare(string sdk, StreamWriter rows)
    {
        foreach (var name in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
        {
            var stock = Describe(Path.Combine(Variants.DirectoryOf(sdk, "stock"), name));
            var patched = Describe(Path.Combine(Variants.DirectoryOf(sdk, "patched"), name));
            foreach (var section in stock.Keys)
            {
                // Внутренние члены патчи добавлять могут, их список приводится для сведения.
                string[] Only(string[] lines) => [.. lines.Where(l => section != Hidden || !Generated.Any(l.Contains))];
                var (gone, extra) = (Only([.. stock[section].Except(patched[section])]), Only([.. patched[section].Except(stock[section])]));
                rows.WriteLine(Row.Join(sdk, name, section, "stock", stock[section].Count, "", 1));
                Write("removed", gone);
                Write("added", extra);

                void Write(string change, string[] lines)
                {
                    foreach (var line in lines.Order(StringComparer.Ordinal))
                        rows.WriteLine(Row.Join(sdk, name, section, change, 1, line, section is Image or Hidden || Cosmetic.Any(line.Contains) ? 1 : 0));
                }
            }
        }
    }

    private static Dictionary<string, HashSet<string>> Describe(string path)
    {
        using var pe = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
        var reader = pe.GetMetadataReader();
        var names = new Names(reader);
        var (identity, image, attributes, references, visible, hidden, resources) =
            (new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>());

        identity.Add(AssemblyName.GetAssemblyName(path).FullName);
        image.Add(pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size > 0 ? "machine code (ReadyToRun)" : "IL only");
        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            references.Add($"{reader.GetString(reference.Name)} {reference.Version}");
        }
        AddAttributes(reader.GetAssemblyDefinition().GetCustomAttributes(), "", attributes);
        foreach (var handle in reader.ExportedTypes)
        {
            var type = reader.GetExportedType(handle);
            visible.Add($"forwarded {reader.GetString(type.Namespace)}.{reader.GetString(type.Name)}");
        }

        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var open = IsVisible(type);
            var target = open ? visible : hidden;
            var name = names.GetTypeFromDefinition(reader, handle, 0);
            var context = new Generics(type.GetGenericParameters(), default);
            var bases = type.GetInterfaceImplementations().Select(i => names.Name(reader.GetInterfaceImplementation(i).Interface, context))
                .Prepend(names.Name(type.BaseType, context)).Where(b => open == IsOpenName(b) || !open);
            target.Add($"{type.Attributes & ~TypeAttributes.BeforeFieldInit} {name}{Parameters(type.GetGenericParameters(), context)} : {string.Join(", ", bases)}");
            AddAttributes(type.GetCustomAttributes(), name, target);

            foreach (var definition in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(definition);
                var generics = new Generics(type.GetGenericParameters(), method.GetGenericParameters());
                var signature = method.DecodeSignature(names, generics);
                var parameters = method.GetParameters().Select(reader.GetParameter).ToArray();
                var member = $"{name}.{reader.GetString(method.Name)}{Parameters(method.GetGenericParameters(), generics)}({string.Join(", ", signature.ParameterTypes)}) : {signature.ReturnType}";
                var into = open && IsVisibleMethod(definition) ? visible : hidden;
                into.Add($"{method.Attributes} {member} [{string.Join(", ", parameters.Select(p => $"{p.SequenceNumber} {reader.GetString(p.Name)} {p.Attributes}{Constant(p.GetDefaultValue())}"))}]");
                AddAttributes(method.GetCustomAttributes(), member, into);
                foreach (var parameter in parameters)
                    AddAttributes(parameter.GetCustomAttributes(), $"{member} parameter {parameter.SequenceNumber}", into);
            }
            foreach (var field in type.GetFields().Select(reader.GetFieldDefinition))
            {
                var access = field.Attributes & FieldAttributes.FieldAccessMask;
                var into = open && access is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem ? visible : hidden;
                var member = $"{name}.{reader.GetString(field.Name)} : {field.DecodeSignature(names, context)}";
                into.Add($"{field.Attributes} {member}{Constant(field.GetDefaultValue())}");
                AddAttributes(field.GetCustomAttributes(), member, into);
            }
            foreach (var property in type.GetProperties().Select(reader.GetPropertyDefinition))
            {
                var accessors = property.GetAccessors();
                var shown = open && (IsVisibleMethod(accessors.Getter) || IsVisibleMethod(accessors.Setter));
                AddAttributes(property.GetCustomAttributes(), $"{name}.{reader.GetString(property.Name)}", shown ? visible : hidden);
            }
        }

        foreach (var handle in reader.ManifestResources)
        {
            var resource = reader.GetManifestResource(handle);
            var block = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
            var blob = block.GetReader((int)resource.Offset, block.Length - (int)resource.Offset);
            var bytes = blob.ReadBytes(blob.ReadInt32());
            var name = reader.GetString(resource.Name);
            resources.Add($"{name} {resource.Attributes}{(name.EndsWith(".resources") ? "" : " " + Convert.ToHexString(SHA256.HashData(bytes)))}");
            if (!name.EndsWith(".resources"))
                continue;
            using var strings = new System.Resources.ResourceReader(new MemoryStream(bytes));
            foreach (System.Collections.DictionaryEntry entry in strings)
                resources.Add($"{name} {entry.Key} = {entry.Value}");
        }

        return new()
        {
            ["identity"] = identity, [Image] = image, ["assembly attributes"] = attributes, ["references"] = references,
            ["public API"] = visible, [Hidden] = hidden, ["resources"] = resources,
        };

        // Имя с угловыми скобками или внутренний базовый тип наружу не видны.
        bool IsOpenName(string text) => !text.Contains("<>");

        bool IsVisibleMethod(MethodDefinitionHandle handle) => !handle.IsNil
            && (reader.GetMethodDefinition(handle).Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

        bool IsVisible(TypeDefinition type) => (type.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public => true,
            TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem => IsVisible(reader.GetTypeDefinition(type.GetDeclaringType())),
            _ => false,
        };

        string Constant(ConstantHandle handle)
        {
            if (handle.IsNil)
                return "";
            var constant = reader.GetConstant(handle);
            return $" = {reader.GetBlobReader(constant.Value).ReadConstant(constant.TypeCode) ?? "null"}";
        }

        string Parameters(GenericParameterHandleCollection handles, Generics context) => handles.Count == 0 ? "" : "<" + string.Join(", ", handles.Select(h =>
        {
            var parameter = reader.GetGenericParameter(h);
            return $"{parameter.Attributes} {reader.GetString(parameter.Name)} : {string.Join(" & ", parameter.GetConstraints().Select(c => names.Name(reader.GetGenericParameterConstraint(c).Type, context)))}";
        })) + ">";

        void AddAttributes(CustomAttributeHandleCollection handles, string owner, HashSet<string> into)
        {
            foreach (var attribute in handles.Select(reader.GetCustomAttribute))
            {
                var type = attribute.Constructor.Kind == HandleKind.MemberReference
                    ? reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent
                    : reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType();
                var value = reader.GetBlobReader(attribute.Value);
                var bytes = value.ReadBytes(value.Length);
                var text = string.Concat(bytes.Select(b => b is >= 32 and < 127 ? ((char)b).ToString() : $"\\{b:x2}"));
                // Номер автомата async-метода в имени его типа сдвигается от любой правки файла.
                into.Add($"{owner} [{names.Name(type, default)}({StateMachine().Replace(text, ">d__N")})]");
            }
        }
    }

    private readonly record struct Generics(GenericParameterHandleCollection Type, GenericParameterHandleCollection Method);

    private sealed class Names(MetadataReader reader) : ISignatureTypeProvider<string, Generics>
    {
        public string Name(EntityHandle handle, Generics context) => handle.IsNil ? "" : handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
            _ => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, context),
        };

        public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle handle, byte kind)
        {
            var type = r.GetTypeDefinition(handle);
            var name = r.GetString(type.Name);
            return type.GetDeclaringType() is { IsNil: false } outer
                ? $"{GetTypeFromDefinition(r, outer, 0)}+{name}"
                : type.Namespace.IsNil ? name : $"{r.GetString(type.Namespace)}.{name}";
        }

        public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle handle, byte kind)
        {
            var type = r.GetTypeReference(handle);
            var name = r.GetString(type.Name);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? $"{GetTypeFromReference(r, (TypeReferenceHandle)type.ResolutionScope, 0)}+{name}"
                : $"{r.GetString(type.Namespace)}.{name}";
        }

        public string GetTypeFromSpecification(MetadataReader r, Generics context, TypeSpecificationHandle handle, byte kind) => Name(handle, context);
        public string GetArrayType(string element, ArrayShape shape) => $"{element}[{new string(',', shape.Rank - 1)}]";
        public string GetSZArrayType(string element) => element + "[]";
        public string GetByReferenceType(string element) => element + "&";
        public string GetPointerType(string element) => element + "*";
        public string GetPinnedType(string element) => element;
        public string GetPrimitiveType(PrimitiveTypeCode code) => code.ToString();
        public string GetGenericInstantiation(string type, ImmutableArray<string> arguments) => $"{type}<{string.Join(", ", arguments)}>";
        public string GetGenericTypeParameter(Generics context, int index) => "!" + index;
        public string GetGenericMethodParameter(Generics context, int index) => "!!" + index;
        public string GetModifiedType(string modifier, string type, bool required) => $"{type} {(required ? "modreq" : "modopt")}({modifier})";
        public string GetFunctionPointerType(MethodSignature<string> signature) => $"fnptr({string.Join(", ", signature.ParameterTypes)}) : {signature.ReturnType}";
    }
}
