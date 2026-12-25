using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Sfah.Worker;

/// <summary>
/// Что изменилось в ссылочной сборке проекта для зависимых от него. Правила те же, что у <see cref="SignatureDiff"/>: разница
/// описывается именами членов, а если именами её не описать, зависимый проект проверяется целиком.
/// </summary>
/// <param name="Names">Имена добавленных, удалённых и изменённых членов.</param>
/// <param name="Types">Имена (в метаданных) типов, у которых изменился список членов.</param>
internal sealed record ReferenceDiff(ImmutableHashSet<string> Names, ImmutableHashSet<string> Types)
{
    private static readonly ConcurrentDictionary<(string, string), ReferenceDiff?> _known = new();

    /// <summary>Разница или null, если она слишком широкая. Файлы лежат в хранилище по содержимому, поэтому ответ для пары постоянен.</summary>
    public static ReferenceDiff? Get(string before, string after)
    {
        if (_known.Count > 1000)
            _known.Clear();
        return _known.GetOrAdd((before, after), static pair => Compute(pair.Item1, pair.Item2));
    }

    private static ReferenceDiff? Compute(string before, string after)
    {
        var (old, current) = (new AssemblyShape(before), new AssemblyShape(after));
        if (old.Header != current.Header || old.Types.Count != current.Types.Count)
            return null;

        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var types = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var (name, type) in current.Types)
        {
            if (!old.Types.TryGetValue(name, out var previous) || previous.Header != type.Header)
                return null;
            if (previous.Members.Select(m => m.Text).SequenceEqual(type.Members.Select(m => m.Text)))
                continue;
            if (type.IsClosed || SignatureDiff.IsKnownToCompiler(name))
                return null;
            types.Add(name);
            var (a, b) = (ByName(previous), ByName(type));
            foreach (var changed in a.Select(g => g.Key).Union(b.Select(g => g.Key), StringComparer.Ordinal))
            {
                if (a[changed].Select(m => m.Text).SequenceEqual(b[changed].Select(m => m.Text)))
                    continue;
                names.Add(changed);
                var kept = a[changed].Select(m => m.Text).Intersect(b[changed].Select(m => m.Text)).ToHashSet(StringComparer.Ordinal);
                if (a[changed].Concat(b[changed]).Any(m => m.IsBroad && !kept.Contains(m.Text)))
                    return null;
            }
        }
        return new ReferenceDiff(names.ToImmutable(), types.ToImmutable());

        static ILookup<string, Member> ByName(TypeShape type) =>
            type.Members.SelectMany(m => m.Names.Select(name => (name, m))).ToLookup(p => p.name, p => p.m, StringComparer.Ordinal);
    }

    private sealed record Member(string[] Names, string Text, bool IsBroad);

    /// <param name="IsClosed">Перечисление или делегат: любое изменение члена меняет сам тип.</param>
    private sealed record TypeShape(string Header, bool IsClosed, List<Member> Members);

    /// <summary>Содержимое сборки в виде строк, которые совпадают тогда и только тогда, когда совпадает её смысл для компилятора.</summary>
    private sealed class AssemblyShape : ISignatureTypeProvider<string, object?>
    {
        private const string Services = "System.Runtime.CompilerServices.";

        private readonly MetadataReader _reader;

        // Есть ли в последней прочитанной сигнатуре что-то, к чему относится nullable.
        private bool _annotated;

        public string Header { get; }
        public Dictionary<string, TypeShape> Types { get; } = new(StringComparer.Ordinal);

        public AssemblyShape(string path)
        {
            using var file = File.OpenRead(path);
            using var image = new PEReader(file, PEStreamOptions.PrefetchMetadata);
            _reader = image.GetMetadataReader();
            Header = DescribeAssembly();
            foreach (var handle in _reader.TypeDefinitions)
                Types.Add(NameOf(handle), DescribeType(handle));
        }

        private string Text(StringHandle handle) => _reader.GetString(handle);

        private string Bytes(BlobHandle handle) => Convert.ToHexString(_reader.GetBlobBytes(handle));

        private string DescribeAssembly()
        {
            var text = new StringBuilder();
            var assembly = _reader.GetAssemblyDefinition();
            text.Append($"{Text(assembly.Name)} {assembly.Version} {Text(assembly.Culture)} {Bytes(assembly.PublicKey)} {assembly.Flags}\n");
            text.Append(Attributes(assembly.GetCustomAttributes(), "System.Reflection.AssemblyInformationalVersionAttribute", Services + "ExtensionAttribute"));
            text.Append(Attributes(_reader.GetModuleDefinition().GetCustomAttributes()));
            foreach (var reference in _reader.AssemblyReferences.Select(_reader.GetAssemblyReference)
                         .Select(r => $"ref {Text(r.Name)} {r.Version} {Text(r.Culture)} {Bytes(r.PublicKeyOrToken)} {r.Flags}\n").Order(StringComparer.Ordinal))
                text.Append(reference);
            foreach (var handle in _reader.ExportedTypes)
            {
                var type = _reader.GetExportedType(handle);
                text.Append($"exported {Text(type.Namespace)}.{Text(type.Name)} {type.Implementation.Kind} {type.Attributes}\n");
            }
            foreach (var handle in _reader.AssemblyFiles)
                text.Append($"file {Text(_reader.GetAssemblyFile(handle).Name)}\n");
            return text.ToString();
        }

        private TypeShape DescribeType(TypeDefinitionHandle handle)
        {
            var type = _reader.GetTypeDefinition(handle);
            var context = Context(type);
            var baseType = type.BaseType.IsNil ? "" : TypeName(type.BaseType);
            var isInterface = type.Attributes.HasFlag(TypeAttributes.Interface);
            var isStruct = baseType == "System.ValueType" || baseType.EndsWith("]System.ValueType", StringComparison.Ordinal);
            var isClosed = baseType.EndsWith("System.Enum", StringComparison.Ordinal) || baseType.EndsWith("System.MulticastDelegate", StringComparison.Ordinal);

            var layout = type.GetLayout();
            var header = new StringBuilder($"{type.Attributes} {layout.Size} {layout.PackingSize} : {baseType}");
            header.Append(Nullable(type.GetCustomAttributes(), context, baseType.Contains('<'))).Append('\n');
            foreach (var item in type.GetInterfaceImplementations().Select(_reader.GetInterfaceImplementation))
            {
                var name = TypeName(item.Interface);
                header.Append(name).Append(Nullable(item.GetCustomAttributes(), context, name.Contains('<'))).Append(Attributes(item.GetCustomAttributes())).Append('\n');
            }
            header.Append(GenericParameters(type.GetGenericParameters(), context));
            header.Append(Attributes(type.GetCustomAttributes(), Services + "ExtensionAttribute"));

            var members = new List<Member>();
            foreach (var item in type.GetFields().Select(_reader.GetFieldDefinition))
            {
                _annotated = false;
                var signature = item.DecodeSignature(this, null);
                var isLiteral = item.Attributes.HasFlag(FieldAttributes.Literal);
                var text = $"field {item.Attributes} {Text(item.Name)} {signature}{Nullable(item.GetCustomAttributes(), context, _annotated)}"
                    + $" {Constant(item.GetDefaultValue())} {item.GetOffset()} {Attributes(item.GetCustomAttributes())}";
                Add([Text(item.Name)], text, isLiteral || isStruct);
            }

            var owners = new Dictionary<MethodDefinitionHandle, string>();
            foreach (var item in type.GetProperties().Select(_reader.GetPropertyDefinition))
            {
                _annotated = false;
                var signature = item.DecodeSignature(this, null);
                var name = Text(item.Name);
                var accessors = item.GetAccessors();
                var owner = signature.ParameterTypes.Length > 0 ? "this[]" : Last(name);
                foreach (var accessor in new[] { accessors.Getter, accessors.Setter }.Concat(accessors.Others))
                    owners[accessor] = owner;
                Add([owner, Last(name)], $"property {item.Attributes} {name} {Describe(signature)}{Nullable(item.GetCustomAttributes(), context, _annotated)}"
                    + $" {Constant(item.GetDefaultValue())} {Attributes(item.GetCustomAttributes())}", isBroad: false);
            }
            foreach (var item in type.GetEvents().Select(_reader.GetEventDefinition))
            {
                var name = Text(item.Name);
                var accessors = item.GetAccessors();
                foreach (var accessor in new[] { accessors.Adder, accessors.Remover, accessors.Raiser })
                    owners[accessor] = Last(name);
                Add([Last(name)], $"event {item.Attributes} {name} {TypeName(item.Type)}{Nullable(item.GetCustomAttributes(), context, true)} {Attributes(item.GetCustomAttributes())}", isBroad: false);
            }

            foreach (var methodHandle in type.GetMethods())
            {
                var item = _reader.GetMethodDefinition(methodHandle);
                var name = Text(item.Name);
                string[] names = owners.TryGetValue(methodHandle, out var owner) ? [Last(name), owner] : [Last(name)];
                // Интерфейс со статическим абстрактным членом нельзя подставить аргументом типа.
                var isBroad = name.StartsWith("op_", StringComparison.Ordinal) || Last(name).StartsWith("op_", StringComparison.Ordinal)
                    || isInterface && item.Attributes.HasFlag(MethodAttributes.Static);
                Add(names, $"method {name} {DescribeMethod(item, context)}", isBroad);
            }
            foreach (var item in type.GetMethodImplementations().Select(_reader.GetMethodImplementation))
            {
                var name = MethodName(item.MethodDeclaration);
                Add([Last(name)], $"implements {name} {MethodName(item.MethodBody)}", Last(name).StartsWith("op_", StringComparison.Ordinal));
            }
            return new TypeShape(header.ToString(), isClosed, members);

            void Add(string[] names, string text, bool isBroad) =>
                members.Add(new Member([.. names.Distinct()], text, isBroad || text.Contains(Services + "RequiredMemberAttribute", StringComparison.Ordinal)));
        }

        // Имя явной реализации содержит имя интерфейса, а ищут её по имени члена.
        private static string Last(string name) =>
            name.StartsWith('.') ? name : name[(name.LastIndexOf('.') + 1)..];

        private string DescribeMethod(MethodDefinition method, byte outer)
        {
            var context = Context(method.GetCustomAttributes()) ?? outer;
            _annotated = false;
            var signature = method.DecodeSignature(this, null);
            var annotated = _annotated;
            var text = new StringBuilder($"{method.Attributes} {method.ImplAttributes} {Describe(signature)} {Attributes(method.GetCustomAttributes())}");
            text.Append(GenericParameters(method.GetGenericParameters(), context));

            var parameters = method.GetParameters().Select(_reader.GetParameter).ToDictionary(p => p.SequenceNumber);
            for (var i = 0; i <= signature.ParameterTypes.Length; i++)
            {
                // Своя запись о параметре есть не всегда, а nullable действует и без неё.
                var known = parameters.TryGetValue(i, out var parameter);
                var attributes = known ? parameter.GetCustomAttributes() : default;
                text.Append($" [{i}{Nullable(attributes, context, annotated)}");
                if (known)
                    text.Append($" {parameter.Attributes} {Text(parameter.Name)} {Constant(parameter.GetDefaultValue())} {Attributes(attributes)}");
                text.Append(']');
            }
            if (method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
            {
                var import = method.GetImport();
                text.Append($" {import.Attributes} {Text(import.Name)}");
            }
            return text.ToString();
        }

        private static string Describe(MethodSignature<string> signature) =>
            $"{signature.Header} {signature.GenericParameterCount} {signature.RequiredParameterCount} {signature.ReturnType}({string.Join(", ", signature.ParameterTypes)})";

        private string GenericParameters(GenericParameterHandleCollection handles, byte context)
        {
            var text = new StringBuilder();
            foreach (var item in handles.Select(_reader.GetGenericParameter))
            {
                text.Append($"<{item.Index} {item.Attributes} {Text(item.Name)}{Nullable(item.GetCustomAttributes(), context, true)} {Attributes(item.GetCustomAttributes())}");
                foreach (var constraint in item.GetConstraints().Select(_reader.GetGenericParameterConstraint))
                    text.Append($" : {TypeName(constraint.Type)}{Nullable(constraint.GetCustomAttributes(), context, true)}{Attributes(constraint.GetCustomAttributes())}");
                text.Append('>');
            }
            return text.ToString();
        }

        private string Constant(ConstantHandle handle)
        {
            if (handle.IsNil)
                return "";
            var constant = _reader.GetConstant(handle);
            return $"={constant.TypeCode}:{Bytes(constant.Value)}";
        }

        /// <summary>Атрибуты с аргументами. Аннотации nullable сюда не входят: у них своя запись.</summary>
        private string Attributes(CustomAttributeHandleCollection handles, params ReadOnlySpan<string> ignored)
        {
            var text = new StringBuilder();
            foreach (var attribute in handles.Select(_reader.GetCustomAttribute))
            {
                var type = AttributeType(attribute);
                if (type is Services + "NullableAttribute" or Services + "NullableContextAttribute" || ignored.Contains(type))
                    continue;
                text.Append($"[{type} {MethodName(attribute.Constructor)} {Bytes(attribute.Value)}]");
            }
            return text.ToString();
        }

        private string AttributeType(CustomAttribute attribute)
        {
            var type = attribute.Constructor.Kind == HandleKind.MethodDefinition
                ? _reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType()
                : _reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            var name = TypeName(type);
            return name[(name.IndexOf(']') + 1)..];
        }

        private byte? Context(CustomAttributeHandleCollection handles)
        {
            foreach (var attribute in handles.Select(_reader.GetCustomAttribute))
            {
                if (AttributeType(attribute) == Services + "NullableContextAttribute")
                    return _reader.GetBlobBytes(attribute.Value)[2];
            }
            return null;
        }

        private byte Context(TypeDefinition type)
        {
            while (true)
            {
                if (Context(type.GetCustomAttributes()) is { } context)
                    return context;
                if (type.GetDeclaringType() is not { IsNil: false } outer)
                    return Context(_reader.GetModuleDefinition().GetCustomAttributes()) ?? 0;
                type = _reader.GetTypeDefinition(outer);
            }
        }

        /// <summary>
        /// Действующая аннотация. Компилятор выносит самую частую в контекст типа или метода, и от нового члена контекст
        /// может смениться у всех, хотя смысл остальных прежний.
        /// </summary>
        private string Nullable(CustomAttributeHandleCollection handles, byte context, bool isRelevant)
        {
            foreach (var attribute in handles.Select(_reader.GetCustomAttribute))
            {
                if (AttributeType(attribute) != Services + "NullableAttribute")
                    continue;
                var value = _reader.GetBlobBytes(attribute.Value);
                // Пролог, один байт или длина и массив, число именованных аргументов.
                return value.Length == 5 ? $" N{value[2]}" : " N" + Convert.ToHexString(value);
            }
            return isRelevant ? $" N{context}" : "";
        }

        private string MethodName(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    var method = _reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return $"{NameOf(method.GetDeclaringType())} {Describe(method.DecodeSignature(this, null))} {Text(method.Name)}";
                case HandleKind.MemberReference:
                    var reference = _reader.GetMemberReference((MemberReferenceHandle)handle);
                    return $"{TypeName(reference.Parent)} {Describe(reference.DecodeMethodSignature(this, null))} {Text(reference.Name)}";
                default:
                    throw new BadImageFormatException(handle.Kind.ToString());
            }
        }

        private string TypeName(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => NameOf((TypeDefinitionHandle)handle),
            HandleKind.TypeReference => GetTypeFromReference(_reader, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(_reader, null, (TypeSpecificationHandle)handle, 0),
            _ => throw new BadImageFormatException(handle.Kind.ToString()),
        };

        private string NameOf(TypeDefinitionHandle handle)
        {
            var type = _reader.GetTypeDefinition(handle);
            var name = Text(type.Name);
            if (type.GetDeclaringType() is { IsNil: false } outer)
                return NameOf(outer) + "+" + name;
            return type.Namespace.IsNil ? name : Text(type.Namespace) + "." + name;
        }

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            _annotated |= rawTypeKind != (byte)SignatureTypeKind.ValueType;
            return NameOf(handle);
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            _annotated |= rawTypeKind != (byte)SignatureTypeKind.ValueType;
            var type = reader.GetTypeReference(handle);
            var name = Text(type.Name);
            switch (type.ResolutionScope.Kind)
            {
                case HandleKind.TypeReference:
                    return GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, rawTypeKind) + "+" + name;
                case HandleKind.AssemblyReference:
                    var assembly = Text(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
                    return $"[{assembly}]{(type.Namespace.IsNil ? "" : Text(type.Namespace) + ".")}{name}";
                default:
                    return $"[]{(type.Namespace.IsNil ? "" : Text(type.Namespace) + ".")}{name}";
            }
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetPrimitiveType(PrimitiveTypeCode typeCode)
        {
            _annotated |= typeCode is PrimitiveTypeCode.String or PrimitiveTypeCode.Object;
            return typeCode.ToString();
        }

        public string GetSZArrayType(string elementType) => Annotated(elementType + "[]");
        public string GetArrayType(string elementType, ArrayShape shape) =>
            Annotated($"{elementType}[{shape.Rank}:{string.Join(',', shape.Sizes)}:{string.Join(',', shape.LowerBounds)}]");
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            Annotated($"{genericType}<{string.Join(", ", typeArguments)}>");
        public string GetGenericMethodParameter(object? genericContext, int index) => Annotated("!!" + index);
        public string GetGenericTypeParameter(object? genericContext, int index) => Annotated("!" + index);
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType + " pinned";
        public string GetFunctionPointerType(MethodSignature<string> signature) => Annotated("fn " + Describe(signature));
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";

        private string Annotated(string type)
        {
            _annotated = true;
            return type;
        }
    }
}
