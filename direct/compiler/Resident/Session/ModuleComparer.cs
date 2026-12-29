// Чем новая версия сборки отличается от прошлой. Обновление допускает разницу только в телах методов.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

using Internal.IL;
using Internal.TypeSystem.Ecma;

namespace ILCompiler
{
    /// <summary>Сравнивает два файла одной сборки по содержимому: номера ссылок и строк могли сдвинуться, имена нет.</summary>
    internal sealed class ModuleComparer
    {
        private readonly Side _old;
        private readonly Side _new;
        private readonly Dictionary<(int, int), bool> _sameToken = new();

        private ModuleComparer(EcmaModule before, EcmaModule after)
        {
            _old = new Side(before.PEReader, before.MetadataReader);
            _new = new Side(after.PEReader, after.MetadataReader);
        }

        /// <summary>Методы с изменившимся телом. Любая другая разница требует полной сборки.</summary>
        /// <param name="interceptors">Атрибуты InterceptsLocation с другим значением: допустимы, пока не попали в метаданные программы.</param>
        public static List<MethodDefinitionHandle> ChangedBodies(EcmaModule before, EcmaModule after, List<CustomAttributeHandle> interceptors)
        {
            var comparer = new ModuleComparer(before, after);
            comparer.CompareDefinitions(interceptors);
            var changed = new List<MethodDefinitionHandle>();
            foreach (MethodDefinitionHandle method in before.MetadataReader.MethodDefinitions)
            {
                if (!comparer.SameBody(method))
                    changed.Add(method);
            }
            return changed;
        }

        private void CompareDefinitions(List<CustomAttributeHandle> interceptors)
        {
            Expect("заголовок файла", _old.Header(), _new.Header());
            Expect("описание сборки", _old.Assembly(), _new.Assembly());
            foreach (TableIndex table in Enum.GetValues<TableIndex>())
            {
                // Ссылки и подписи сравниваются по имени там, где использованы, таблицы отладки бывают только в PDB.
                if (table is TableIndex.TypeRef or TableIndex.MemberRef or TableIndex.TypeSpec or TableIndex.MethodSpec or TableIndex.StandAloneSig || table >= TableIndex.Document)
                    continue;
                Expect($"число определений {table}", _old.Reader.GetTableRowCount(table).ToString(), _new.Reader.GetTableRowCount(table).ToString());
            }
            foreach (TypeDefinitionHandle type in _old.Reader.TypeDefinitions)
                Expect("тип", _old.Type(type), _new.Type(type));
            foreach (FieldDefinitionHandle field in _old.Reader.FieldDefinitions)
            {
                Expect("поле", _old.Field(field), _new.Field(field));
                if (!_old.FieldData(field).SequenceEqual(_new.FieldData(field)))
                    throw new FullBuildRequiredException("изменились данные, записанные при компиляции C#");
            }
            foreach (MethodDefinitionHandle method in _old.Reader.MethodDefinitions)
                Expect("метод", _old.Method(method), _new.Method(method));
            foreach (CustomAttributeHandle attribute in _old.Reader.CustomAttributes)
            {
                Expect("атрибут", _old.Attribute(attribute), _new.Attribute(attribute));
                string value = _new.AttributeValue(attribute);
                if (_old.AttributeValue(attribute) == value)
                    continue;
                // Генераторы кода пишут сюда хеш исходного файла, и он меняется от любой правки. Компилятору значение не нужно.
                // Тип у генераторов объявлен как file, поэтому перед его именем стоит имя файла: <Файл>хеш__InterceptsLocationAttribute.
                string type = _new.AttributeType(attribute);
                if (type != "System.Runtime.CompilerServices.InterceptsLocationAttribute"
                    && !(type.StartsWith("System.Runtime.CompilerServices.<", StringComparison.Ordinal) && type.EndsWith("__InterceptsLocationAttribute", StringComparison.Ordinal)))
                    throw new FullBuildRequiredException($"изменилось значение атрибута: {_new.Attribute(attribute)} {value}");
                interceptors.Add(attribute);
            }
            foreach (ManifestResourceHandle resource in _old.Reader.ManifestResources)
            {
                Expect("ресурс", _old.Resource(resource), _new.Resource(resource));
                if (!_old.ResourceData(resource).SequenceEqual(_new.ResourceData(resource)))
                    throw new FullBuildRequiredException("изменился ресурс");
            }
        }

        private static void Expect(string what, string before, string after)
        {
            if (before == after)
                return;
            string line = after.Split('\n').Except(before.Split('\n')).FirstOrDefault() ?? "порядок или удаление";
            throw new FullBuildRequiredException($"изменилось определение, {what}: {line}");
        }

        private bool SameBody(MethodDefinitionHandle method)
        {
            int before = _old.Reader.GetMethodDefinition(method).RelativeVirtualAddress;
            int after = _new.Reader.GetMethodDefinition(method).RelativeVirtualAddress;
            if (before == 0 || after == 0)
            {
                if (before != after)
                    throw new FullBuildRequiredException("у метода появилось или исчезло тело");
                return true;
            }
            MethodBodyBlock a = _old.File.GetMethodBody(before), b = _new.File.GetMethodBody(after);
            if (a.MaxStack != b.MaxStack || a.LocalVariablesInitialized != b.LocalVariablesInitialized || a.ExceptionRegions.Length != b.ExceptionRegions.Length
                || a.LocalSignature.IsNil != b.LocalSignature.IsNil || (!a.LocalSignature.IsNil && !SameToken(MetadataTokens.GetToken(a.LocalSignature), MetadataTokens.GetToken(b.LocalSignature))))
                return false;
            for (int i = 0; i < a.ExceptionRegions.Length; i++)
            {
                ExceptionRegion x = a.ExceptionRegions[i], y = b.ExceptionRegions[i];
                if (x.Kind != y.Kind || x.TryOffset != y.TryOffset || x.TryLength != y.TryLength || x.HandlerOffset != y.HandlerOffset || x.HandlerLength != y.HandlerLength
                    || x.FilterOffset != y.FilterOffset || x.CatchType.IsNil != y.CatchType.IsNil || (!x.CatchType.IsNil && !SameToken(MetadataTokens.GetToken(x.CatchType), MetadataTokens.GetToken(y.CatchType))))
                    return false;
            }
            return SameCode(a.GetILBytes(), b.GetILBytes());
        }

        private bool SameCode(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;
            var x = new ILReader(a);
            var y = new ILReader(b);
            while (x.HasNext)
            {
                ILOpcode opcode = x.ReadILOpcode();
                if (y.ReadILOpcode() != opcode)
                    return false;
                int start = x.Offset;
                if (HasToken(opcode))
                {
                    if (!SameToken(x.ReadILToken(), y.ReadILToken()))
                        return false;
                    continue;
                }
                x.Skip(opcode);
                y.Skip(opcode);
                if (x.Offset != y.Offset || !a.AsSpan(start, x.Offset - start).SequenceEqual(b.AsSpan(start, x.Offset - start)))
                    return false;
            }
            return true;
        }

        internal static bool HasToken(ILOpcode opcode) => opcode is ILOpcode.jmp or ILOpcode.call or ILOpcode.calli or ILOpcode.callvirt or ILOpcode.cpobj or ILOpcode.ldobj or ILOpcode.ldstr
            or ILOpcode.newobj or ILOpcode.castclass or ILOpcode.isinst or ILOpcode.unbox or ILOpcode.ldfld or ILOpcode.ldflda or ILOpcode.stfld or ILOpcode.ldsfld or ILOpcode.ldsflda
            or ILOpcode.stsfld or ILOpcode.stobj or ILOpcode.box or ILOpcode.newarr or ILOpcode.ldelema or ILOpcode.ldelem or ILOpcode.stelem or ILOpcode.unbox_any or ILOpcode.refanyval
            or ILOpcode.mkrefany or ILOpcode.ldtoken or ILOpcode.ldftn or ILOpcode.ldvirtftn or ILOpcode.initobj or ILOpcode.constrained or ILOpcode.sizeof_;

        private bool SameToken(int a, int b)
        {
            if (!_sameToken.TryGetValue((a, b), out bool same))
                _sameToken.Add((a, b), same = _old.Token(a) == _new.Token(b));
            return same;
        }

        /// <summary>Одна версия файла, изложенная текстом: каждая ссылка заменена полным именем.</summary>
        private sealed class Side : ISignatureTypeProvider<string, object>
        {
            public readonly PEReader File;
            public readonly MetadataReader Reader;

            public Side(PEReader file, MetadataReader reader) => (File, Reader) = (file, reader);

            private string Text(StringHandle handle) => Quote(Reader.GetString(handle));

            // Имена бывают с любыми знаками, длина не даёт двум разным наборам имён слиться в одну строку.
            private static string Quote(string text) => $"{text.Length}'{text}'";

            private string Bytes(BlobHandle handle) => handle.IsNil ? "-" : Convert.ToHexString(Reader.GetBlobBytes(handle));

            public string Token(int token)
            {
                if ((token & 0xFF000000) == 0x70000000)
                    return "string " + Reader.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF));
                return Name(MetadataTokens.EntityHandle(token));
            }

            private string Name(EntityHandle handle)
            {
                if (handle.IsNil)
                    return "-";
                switch (handle.Kind)
                {
                    case HandleKind.TypeReference:
                        TypeReference type = Reader.GetTypeReference((TypeReferenceHandle)handle);
                        return $"ref[{Name(type.ResolutionScope)}]{Text(type.Namespace)}.{Text(type.Name)}";
                    case HandleKind.TypeSpecification:
                        return "spec " + Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null);
                    case HandleKind.MemberReference:
                        MemberReference member = Reader.GetMemberReference((MemberReferenceHandle)handle);
                        return $"member[{Name(member.Parent)}]{Text(member.Name)} " + (member.GetKind() == MemberReferenceKind.Field
                            ? member.DecodeFieldSignature(this, null) : Signature(member.DecodeMethodSignature(this, null)));
                    case HandleKind.MethodSpecification:
                        MethodSpecification method = Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                        return $"instance[{Name(method.Method)}]<{string.Join(',', method.DecodeSignature(this, null))}>";
                    case HandleKind.StandaloneSignature:
                        StandaloneSignature signature = Reader.GetStandaloneSignature((StandaloneSignatureHandle)handle);
                        return signature.GetKind() == StandaloneSignatureKind.LocalVariables
                            ? "locals " + string.Join(',', signature.DecodeLocalSignature(this, null)) : "call " + Signature(signature.DecodeMethodSignature(this, null));
                    case HandleKind.AssemblyReference:
                        AssemblyReference assembly = Reader.GetAssemblyReference((AssemblyReferenceHandle)handle);
                        return $"assembly {Text(assembly.Name)} {assembly.Version} {Text(assembly.Culture)} {(int)assembly.Flags} {Bytes(assembly.PublicKeyOrToken)}";
                    case HandleKind.ModuleReference:
                        return "module " + Text(Reader.GetModuleReference((ModuleReferenceHandle)handle).Name);
                    default:
                        // Строки определений одинаковы в обоих файлах, поэтому номера достаточно.
                        return $"{handle.Kind} {MetadataTokens.GetRowNumber(handle)}";
                }
            }

            private static string Signature(MethodSignature<string> signature) =>
                $"{signature.Header.RawValue} {signature.GenericParameterCount} {signature.RequiredParameterCount} {signature.ReturnType}({string.Join(',', signature.ParameterTypes)})";

            public string Header()
            {
                PEHeaders headers = File.PEHeaders;
                CorHeader cor = headers.CorHeader;
                return $"{headers.IsExe} {headers.CoffHeader.Machine} {cor.Flags} {cor.EntryPointTokenOrRelativeVirtualAddress} {Reader.MetadataVersion}";
            }

            public string Assembly()
            {
                AssemblyDefinition assembly = Reader.GetAssemblyDefinition();
                return $"{Text(Reader.GetModuleDefinition().Name)} {Text(assembly.Name)} {assembly.Version} {Text(assembly.Culture)} {(int)assembly.Flags} {(int)assembly.HashAlgorithm} {Bytes(assembly.PublicKey)}\n"
                    + string.Join('\n', Reader.AssemblyReferences.Select(r => Name(r))) + "\n"
                    + string.Join('\n', Reader.ExportedTypes.Select(h => Reader.GetExportedType(h)).Select(t => $"{(int)t.Attributes} {Text(t.Namespace)}.{Text(t.Name)} {Name(t.Implementation)}")) + "\n"
                    + string.Join('\n', Reader.AssemblyFiles.Select(h => Reader.GetAssemblyFile(h)).Select(f => $"{Text(f.Name)} {Bytes(f.HashValue)}"));
            }

            private string Generics(GenericParameterHandleCollection parameters) => string.Join(';', parameters.Select(h => Reader.GetGenericParameter(h)).Select(p =>
                $"{p.Index} {(int)p.Attributes} {Text(p.Name)}:{string.Join(',', p.GetConstraints().Select(c => Name(Reader.GetGenericParameterConstraint(c).Type)))}"));

            public string Type(TypeDefinitionHandle handle)
            {
                TypeDefinition type = Reader.GetTypeDefinition(handle);
                TypeLayout layout = type.GetLayout();
                var text = new StringBuilder();
                text.Append($"{(int)type.Attributes} {Text(type.Namespace)}.{Text(type.Name)} : {Name(type.BaseType)} in {Name(type.GetDeclaringType())} {layout.Size} {layout.PackingSize} <{Generics(type.GetGenericParameters())}>");
                foreach (InterfaceImplementationHandle h in type.GetInterfaceImplementations())
                    text.Append("\n interface ").Append(Name(Reader.GetInterfaceImplementation(h).Interface));
                foreach (MethodImplementationHandle h in type.GetMethodImplementations())
                {
                    MethodImplementation implementation = Reader.GetMethodImplementation(h);
                    text.Append($"\n override {Name(implementation.MethodDeclaration)} = {Name(implementation.MethodBody)}");
                }
                text.Append("\n fields ").AppendJoin(',', type.GetFields().Select(h => MetadataTokens.GetRowNumber(h))).Append(" methods ").AppendJoin(',', type.GetMethods().Select(h => MetadataTokens.GetRowNumber(h)));
                foreach (PropertyDefinitionHandle h in type.GetProperties())
                {
                    PropertyDefinition property = Reader.GetPropertyDefinition(h);
                    PropertyAccessors accessors = property.GetAccessors();
                    text.Append($"\n property {(int)property.Attributes} {Text(property.Name)} {Signature(property.DecodeSignature(this, null))} {Name(accessors.Getter)} {Name(accessors.Setter)} {string.Join(',', accessors.Others.Select(o => Name(o)))} {Constant(property.GetDefaultValue())}");
                }
                foreach (EventDefinitionHandle h in type.GetEvents())
                {
                    EventDefinition definition = Reader.GetEventDefinition(h);
                    EventAccessors accessors = definition.GetAccessors();
                    text.Append($"\n event {(int)definition.Attributes} {Text(definition.Name)} {Name(definition.Type)} {Name(accessors.Adder)} {Name(accessors.Remover)} {Name(accessors.Raiser)} {string.Join(',', accessors.Others.Select(o => Name(o)))}");
                }
                foreach (DeclarativeSecurityAttributeHandle h in type.GetDeclarativeSecurityAttributes())
                    text.Append("\n security ").Append(Bytes(Reader.GetDeclarativeSecurityAttribute(h).PermissionSet));
                return text.ToString();
            }

            private string Constant(ConstantHandle handle)
            {
                if (handle.IsNil)
                    return "-";
                Constant constant = Reader.GetConstant(handle);
                return $"{constant.TypeCode} {Bytes(constant.Value)}";
            }

            public string Field(FieldDefinitionHandle handle)
            {
                FieldDefinition field = Reader.GetFieldDefinition(handle);
                return $"{(int)field.Attributes} {Text(field.Name)} {field.DecodeSignature(this, null)} {Constant(field.GetDefaultValue())} {field.GetOffset()} {Bytes(field.GetMarshallingDescriptor())}";
            }

            public byte[] FieldData(FieldDefinitionHandle handle)
            {
                FieldDefinition field = Reader.GetFieldDefinition(handle);
                if ((field.Attributes & System.Reflection.FieldAttributes.HasFieldRVA) == 0)
                    return Array.Empty<byte>();
                string signature = field.DecodeSignature(this, null);
                int size = signature switch
                {
                    "Boolean" or "SByte" or "Byte" => 1,
                    "Int16" or "UInt16" or "Char" => 2,
                    "Int32" or "UInt32" or "Single" => 4,
                    "Int64" or "UInt64" or "Double" => 8,
                    _ when signature.StartsWith("TypeDefinition ", StringComparison.Ordinal) =>
                        Reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(int.Parse(signature.AsSpan("TypeDefinition ".Length)))).GetLayout().Size,
                    _ => 0,
                };
                if (size == 0)
                    throw new FullBuildRequiredException($"данные неизвестного размера: {signature}");
                return File.GetSectionData(field.GetRelativeVirtualAddress()).GetContent(0, size).ToArray();
            }

            public string Method(MethodDefinitionHandle handle)
            {
                MethodDefinition method = Reader.GetMethodDefinition(handle);
                MethodImport import = method.GetImport();
                string parameters = string.Join(';', method.GetParameters().Select(h => Reader.GetParameter(h)).Select(p => $"{p.SequenceNumber} {(int)p.Attributes} {Text(p.Name)} {Constant(p.GetDefaultValue())} {Bytes(p.GetMarshallingDescriptor())}"));
                return $"{(int)method.Attributes} {(int)method.ImplAttributes} {Text(method.Name)} {Signature(method.DecodeSignature(this, null))} <{Generics(method.GetGenericParameters())}> ({parameters})"
                    + $" {(int)import.Attributes} {(import.Name.IsNil ? "-" : Text(import.Name))} {Name(import.Module)} {string.Join(',', method.GetDeclarativeSecurityAttributes().Select(h => Bytes(Reader.GetDeclarativeSecurityAttribute(h).PermissionSet)))}";
            }

            public string Attribute(CustomAttributeHandle handle)
            {
                CustomAttribute attribute = Reader.GetCustomAttribute(handle);
                return $"{Name(attribute.Parent)} {Name(attribute.Constructor)}";
            }

            public string AttributeValue(CustomAttributeHandle handle) => Bytes(Reader.GetCustomAttribute(handle).Value);

            /// <summary>Имя атрибута, описанного в этой же сборке, у остальных пусто.</summary>
            public string AttributeType(CustomAttributeHandle handle)
            {
                EntityHandle constructor = Reader.GetCustomAttribute(handle).Constructor;
                if (constructor.Kind != HandleKind.MethodDefinition)
                    return "";
                TypeDefinition type = Reader.GetTypeDefinition(Reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
                return Reader.GetString(type.Namespace) + "." + Reader.GetString(type.Name);
            }

            public string Resource(ManifestResourceHandle handle)
            {
                ManifestResource resource = Reader.GetManifestResource(handle);
                return $"{(int)resource.Attributes} {Text(resource.Name)} {Name(resource.Implementation)}";
            }

            public ReadOnlySpan<byte> ResourceData(ManifestResourceHandle handle)
            {
                ManifestResource resource = Reader.GetManifestResource(handle);
                if (!resource.Implementation.IsNil)
                    return default;
                BlobReader data = File.GetSectionData(File.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress).GetReader();
                data.Offset = checked((int)resource.Offset);
                int length = data.ReadInt32();
                return data.ReadBytes(length);
            }

            // Имена типов в подписях.
            public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
            public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Name(handle);
            public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => rawTypeKind + Name(handle);
            public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => Name(handle);
            public string GetSZArrayType(string elementType) => elementType + "[]";
            public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{shape.Rank};{string.Join(',', shape.Sizes)};{string.Join(',', shape.LowerBounds)}]";
            public string GetByReferenceType(string elementType) => elementType + "&";
            public string GetPointerType(string elementType) => elementType + "*";
            public string GetPinnedType(string elementType) => elementType + " pinned";
            public string GetFunctionPointerType(MethodSignature<string> signature) => $"function({Signature(signature)})";
            public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(',', typeArguments)}>";
            public string GetGenericMethodParameter(object genericContext, int index) => "!!" + index;
            public string GetGenericTypeParameter(object genericContext, int index) => "!" + index;
            public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType} {(isRequired ? "required" : "optional")}({modifier})";
        }
    }
}
