using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeGen;
using Microsoft.CodeAnalysis.Debugging;
using Microsoft.CodeAnalysis.Emit;

namespace Sfah.Worker;

/// <summary>Чем файл PDB на новом месте отличается от прежнего.</summary>
/// <param name="Path">Имя документа на новом месте.</param>
/// <param name="IsSource">Документ с этим новым именем — файл самой компиляции, а не назван в <c>#line</c>.</param>
/// <param name="Source">Документ с этим новым именем, если его текст здесь другой, иначе null.</param>
/// <param name="SourceLink">Содержимое файла SourceLink нового места.</param>
/// <param name="References">Прежние отметки сборок, на которые ссылается проект, и нынешние.</param>
internal sealed record PdbChanges(
    Func<string, string> Path, Func<string, bool> IsSource, Func<string, MovedDocument?> Source, byte[]? SourceLink,
    IReadOnlyDictionary<ReferenceStamp, ReferenceStamp> References);

/// <param name="Embedded">Вложенный в PDB текст.</param>
/// <param name="Text">Как сдвинулся текст, если он создан генератором.</param>
internal sealed record MovedDocument(ImmutableArray<byte> Checksum, ImmutableArray<byte> Embedded, MovedText? Text);

/// <summary>Точка останова. Создать такую же из библиотеки снаружи нельзя.</summary>
internal readonly record struct MovedPoint(DocumentHandle Document, int Offset, bool IsHidden, int StartLine, int StartColumn, int EndLine, int EndColumn);

/// <summary>Отметка сборки, по которой её находят отладочные инструменты: время, размер и MVID.</summary>
internal readonly record struct ReferenceStamp(int Time, int Size, Guid Mvid);

/// <summary>
/// Переписывает Portable PDB для другого worktree. Блобы в куче лежат в порядке, в котором их добавлял Roslyn, одинаковые — один раз.
/// Поэтому здесь повторяются те же добавления в том же порядке, что и в <c>MetadataWriter.BuildMetadataAndIL</c>, а файл собирает та же библиотека.
/// </summary>
internal sealed class MovedPdb
{
    private readonly MetadataReader _reader;
    private readonly PdbChanges _changes;
    private readonly Func<MethodDefinitionHandle, Func<int, int>?> _offsets;
    private readonly MetadataBuilder _builder = new();

    private readonly List<(BlobHandle Name, BlobHandle Hash, BlobHandle Embedded)> _documents = [];
    private readonly List<BlobHandle> _imports = [];
    private readonly Dictionary<MethodDebugInformationHandle, BlobHandle> _points = [];
    private readonly Dictionary<LocalConstantHandle, BlobHandle> _constants = [];
    private readonly Dictionary<CustomDebugInformationHandle, BlobHandle> _custom = [];
    private readonly Dictionary<string, MovedDocument?> _sources = new(StringComparer.Ordinal);

    private MovedPdb(MetadataReader reader, PdbChanges changes, Func<MethodDefinitionHandle, Func<int, int>?> offsets) =>
        (_reader, _changes, _offsets) = (reader, changes, offsets);

    /// <param name="offsets">Новое смещение от начала метода по прежнему или null, если текст метода не сдвинулся.</param>
    /// <param name="rows">Число строк в таблицах самой сборки.</param>
    /// <param name="algorithm">Чем посчитана контрольная сумма PDB.</param>
    /// <exception cref="NotMovableException">Точный результат получить нельзя.</exception>
    public static (BlobBuilder Content, BlobContentId Id, ImmutableArray<byte> Hash) Move(
        MetadataReader reader, PdbChanges changes, Func<MethodDefinitionHandle, Func<int, int>?> offsets, ImmutableArray<int> rows, HashAlgorithmName algorithm)
    {
        var pdb = new MovedPdb(reader, changes, offsets);
        pdb.CheckOrder();
        pdb.CopyGuids();
        pdb.CopyBlobs();
        pdb.CopyTables();
        var hash = ImmutableArray<byte>.Empty;
        // Сжатый PDB внутри сборки зависит от того, какими частями он подан, а размер частей задаёт этот класс.
        var content = Microsoft.Cci.PooledBlobBuilder.GetInstance(zero: true);
        var id = new PortablePdbBuilder(pdb._builder, rows, reader.DebugMetadataHeader!.EntryPoint, blobs =>
        {
            using var incremental = IncrementalHash.CreateHash(algorithm);
            foreach (var blob in blobs)
                incremental.AppendData(blob.GetBytes());
            hash = [.. incremental.GetHashAndReset()];
            return BlobContentId.FromHash(hash);
        }).Serialize(content);
        return (content, id, hash);
    }

    /// <summary>
    /// Документы без кода Roslyn записывает в конце по алфавиту полных путей. Файлы одного worktree при переезде порядка не меняют,
    /// а относительно посторонних, например из пакета NuGet, могут.
    /// </summary>
    private void CheckOrder()
    {
        var names = _reader.Documents.Select(handle => _reader.GetString(_reader.GetDocument(handle).Name)).ToList();
        var moving = names.Select(name => (Old: name, New: _changes.Path(name))).Where(pair => pair.Old != pair.New).ToList();
        if (moving.Count == 0)
            return;
        foreach (var name in names.Where(name => _changes.Path(name) == name))
        {
            if (moving.Any(pair => Math.Sign(Comparer<string>.Default.Compare(pair.Old, name)) != Math.Sign(Comparer<string>.Default.Compare(pair.New, name))))
                throw new NotMovableException("порядок документов в PDB зависит от пути");
        }
    }

    private void CopyGuids()
    {
        for (var index = 1; index <= _reader.GetHeapSize(HeapIndex.Guid) / 16; index++)
        {
            if (MetadataTokens.GetHeapOffset(_builder.GetOrAddGuid(_reader.GetGuid(MetadataTokens.GuidHandle(index)))) != index)
                throw new NotMovableException("повтор в куче GUID");
        }
    }

    private void CopyBlobs()
    {
        // Сначала идут файлы компиляции в порядке командной строки, остальные документы — при первом упоминании.
        var sources = _reader.Documents.TakeWhile(handle => _changes.IsSource(_changes.Path(_reader.GetString(_reader.GetDocument(handle).Name)))).Count();
        AddDocuments(sources);
        AddImports(1);
        AddTypes();
        foreach (var kind in new[] { PortableCustomDebugInfoKinds.SourceLink, PortableCustomDebugInfoKinds.CompilationOptions, PortableCustomDebugInfoKinds.CompilationMetadataReferences })
        {
            foreach (var (handle, row) in InfoOf(EntityHandle.ModuleDefinition).Where(info => KindOf(info.Row) == kind))
                _custom[handle] = _builder.GetOrAddBlob(kind == PortableCustomDebugInfoKinds.SourceLink ? _changes.SourceLink ?? _reader.GetBlobBytes(row.Value)
                    : kind == PortableCustomDebugInfoKinds.CompilationMetadataReferences ? MoveReferences(row.Value) : _reader.GetBlobBytes(row.Value));
        }
        foreach (var handle in _reader.MethodDebugInformation)
            AddMethod(handle);
        AddDocuments(_reader.Documents.Count);
    }

    private IEnumerable<(CustomDebugInformationHandle Handle, CustomDebugInformation Row)> InfoOf(EntityHandle parent) =>
        _reader.GetCustomDebugInformation(parent).Select(handle => (handle, _reader.GetCustomDebugInformation(handle)));

    private Guid KindOf(CustomDebugInformation row) => _reader.GetGuid(row.Kind);

    private void AddPlain(CustomDebugInformationHandle handle, CustomDebugInformation row) =>
        _custom[handle] = row.Value.IsNil ? default : _builder.GetOrAddBlob(_reader.GetBlobBytes(row.Value));

    /// <summary>Документы типов без кода. Roslyn обходит типы не в порядке таблицы, но их блобы не меняются, и порядок виден по куче.</summary>
    private void AddTypes()
    {
        var types = _reader.CustomDebugInformation.Select(handle => (Handle: handle, Row: _reader.GetCustomDebugInformation(handle)))
            .Where(info => info.Row.Parent.Kind == HandleKind.TypeDefinition).OrderBy(info => MetadataTokens.GetHeapOffset(info.Row.Value)).ToList();
        var gone = types.Count == 0 ? [] : FindGoneParts();
        foreach (var (handle, row) in types)
        {
            // Первым этот блоб добавила часть пути, которой больше нет, и место следующего добавления неизвестно.
            if (gone.Contains(row.Value))
                throw new NotMovableException("часть пути совпала с другим блобом PDB");
            for (var documents = _reader.GetBlobReader(row.Value); documents.RemainingBytes > 0;)
                AddDocuments(documents.ReadCompressedInteger());
            AddPlain(handle, row);
        }
    }

    /// <summary>Части прежних имён, которых в новом имени того же документа нет.</summary>
    private HashSet<BlobHandle> FindGoneParts()
    {
        var gone = new HashSet<BlobHandle>();
        foreach (var handle in _reader.Documents)
        {
            var name = _reader.GetDocument(handle).Name;
            var old = _reader.GetString(name);
            var moved = _changes.Path(old);
            if (moved == old)
                continue;
            var parts = moved.Split('/', '\\').ToHashSet(StringComparer.Ordinal);
            var blob = _reader.GetBlobReader((BlobHandle)name);
            blob.ReadByte();
            while (blob.RemainingBytes > 0)
            {
                var part = blob.ReadBlobHandle();
                if (!part.IsNil && !gone.Contains(part) && !parts.Contains(_reader.GetBlobReader(part).ReadUTF8(_reader.GetBlobReader(part).Length)))
                    gone.Add(part);
            }
        }
        return gone;
    }

    /// <summary>В каком порядке Roslyn добавляет сведения об одном методе или переменной. В таблице они отсортированы по виду.</summary>
    private static readonly Guid[] s_order =
    [
        PortableCustomDebugInfoKinds.DynamicLocalVariables, PortableCustomDebugInfoKinds.TupleElementNames,
        PortableCustomDebugInfoKinds.AsyncMethodSteppingInformationBlob, PortableCustomDebugInfoKinds.PrimaryConstructorInformationBlob,
        PortableCustomDebugInfoKinds.StateMachineHoistedLocalScopes, PortableCustomDebugInfoKinds.EncLocalSlotMap,
        PortableCustomDebugInfoKinds.EncLambdaAndClosureMap, PortableCustomDebugInfoKinds.EncStateMachineStateMap,
    ];

    /// <summary>Порядок добавлений из <c>MetadataWriter.SerializeMethodDebugInfo</c>.</summary>
    private void AddMethod(MethodDebugInformationHandle handle)
    {
        var method = handle.ToDefinitionHandle();
        _points[handle] = AddPoints(_reader.GetMethodDebugInformation(handle));
        foreach (var scopeHandle in _reader.GetLocalScopes(method))
        {
            var scope = _reader.GetLocalScope(scopeHandle);
            AddImports(MetadataTokens.GetRowNumber(scope.ImportScope));
            foreach (var variable in scope.GetLocalVariables())
                AddLocal(variable);
            foreach (var constant in scope.GetLocalConstants())
            {
                _constants[constant] = _builder.GetOrAddBlob(_reader.GetBlobBytes(_reader.GetLocalConstant(constant).Signature));
                AddLocal(constant);
            }
        }
        var offsets = _offsets(method);
        foreach (var (info, row) in InfoOf(method).OrderBy(info => Array.IndexOf(s_order, KindOf(info.Row))))
        {
            if (offsets is null)
                AddPlain(info, row);
            else
                _custom[info] = row.Value.IsNil ? default : MoveOffsets(row, offsets);
        }

        void AddLocal(EntityHandle local)
        {
            foreach (var (info, row) in InfoOf(local).OrderBy(info => Array.IndexOf(s_order, KindOf(info.Row))))
                AddPlain(info, row);
        }
    }

    private BlobHandle MoveOffsets(CustomDebugInformation row, Func<int, int> offsets)
    {
        var old = _reader.GetBlobContent(row.Value);
        var moved = new BlobBuilder();
        var kind = KindOf(row);
        if (kind == PortableCustomDebugInfoKinds.EncLocalSlotMap)
        {
            var info = EditAndContinueMethodDebugInformation.Create(old, default);
            new EditAndContinueMethodDebugInformation(info.MethodOrdinal, info.LocalSlots.SelectAsArray(slot =>
                slot.SynthesizedKind.IsLongLived() ? new LocalSlotDebugInfo(slot.SynthesizedKind, new LocalDebugId(offsets(slot.Id.SyntaxOffset), slot.Id.Ordinal)) : slot),
                info.Closures, info.Lambdas, info.StateMachineStates).SerializeLocalSlots(moved);
        }
        else if (kind == PortableCustomDebugInfoKinds.EncLambdaAndClosureMap)
        {
            var info = EditAndContinueMethodDebugInformation.Create(default, old);
            new EditAndContinueMethodDebugInformation(info.MethodOrdinal, info.LocalSlots,
                info.Closures.SelectAsArray(closure => new ClosureDebugInfo(offsets(closure.SyntaxOffset), closure.ClosureId)),
                info.Lambdas.SelectAsArray(lambda => new LambdaDebugInfo(offsets(lambda.SyntaxOffset), lambda.LambdaId, lambda.ClosureOrdinal)),
                info.StateMachineStates).SerializeLambdaMap(moved);
        }
        else if (kind == PortableCustomDebugInfoKinds.EncStateMachineStateMap)
        {
            var info = EditAndContinueMethodDebugInformation.Create(default, default, old);
            new EditAndContinueMethodDebugInformation(info.MethodOrdinal, info.LocalSlots, info.Closures, info.Lambdas,
                info.StateMachineStates.SelectAsArray(state => new StateMachineStateDebugInfo(offsets(state.SyntaxOffset), state.AwaitId, state.StateNumber))).SerializeStateMachineStates(moved);
        }
        else
        {
            return _builder.GetOrAddBlob(old);
        }
        return _builder.GetOrAddBlob(moved);
    }

    /// <summary>Точки останова метода и документы, которые он упомянул первым.</summary>
    private BlobHandle AddPoints(MethodDebugInformation method)
    {
        if (method.SequencePointsBlob.IsNil)
            return default;
        var points = method.GetSequencePoints()
            .Select(point => new MovedPoint(point.Document, point.Offset, point.IsHidden, point.StartLine, point.StartColumn, point.EndLine, point.EndColumn)).ToList();
        var isMoved = false;
        for (var index = 0; index < points.Count; index++)
        {
            var point = points[index];
            AddDocuments(MetadataTokens.GetRowNumber(point.Document));
            if (point.IsHidden || SourceOf(point.Document)?.Text is not { HasMovedColumns: true } text)
                continue;
            var (start, end) = (text.MoveColumn(point.StartLine, point.StartColumn), text.MoveColumn(point.EndLine, point.EndColumn));
            if (start == point.StartColumn && end == point.EndColumn)
                continue;
            isMoved = true;
            points[index] = point with { StartColumn = start, EndColumn = end };
        }
        return isMoved ? WritePoints(method, points) : _builder.GetOrAddBlob(_reader.GetBlobBytes(method.SequencePointsBlob));
    }

    private MovedDocument? SourceOf(DocumentHandle handle)
    {
        var path = _changes.Path(_reader.GetString(_reader.GetDocument(handle).Name));
        if (!_sources.TryGetValue(path, out var source))
            _sources[path] = source = _changes.Source(path);
        return source;
    }

    /// <summary>Формат описан в <c>MetadataWriter.SerializeSequencePoints</c>.</summary>
    private BlobHandle WritePoints(MethodDebugInformation method, List<MovedPoint> points)
    {
        var writer = new BlobBuilder();
        writer.WriteCompressedInteger(method.LocalSignature.IsNil ? 0 : MetadataTokens.GetRowNumber(method.LocalSignature));
        var document = method.Document;
        MovedPoint? previous = null;
        for (var index = 0; index < points.Count; index++)
        {
            var point = points[index];
            if (point.Document != document)
            {
                if (!document.IsNil)
                    writer.WriteCompressedInteger(0);
                writer.WriteCompressedInteger(MetadataTokens.GetRowNumber(point.Document));
                document = point.Document;
            }
            writer.WriteCompressedInteger(index > 0 ? point.Offset - points[index - 1].Offset : point.Offset);
            if (point.IsHidden)
            {
                writer.WriteInt16(0);
                continue;
            }
            writer.WriteCompressedInteger(point.EndLine - point.StartLine);
            if (point.EndLine == point.StartLine)
                writer.WriteCompressedInteger(point.EndColumn - point.StartColumn);
            else
                writer.WriteCompressedSignedInteger(point.EndColumn - point.StartColumn);
            if (previous is { } last)
            {
                writer.WriteCompressedSignedInteger(point.StartLine - last.StartLine);
                writer.WriteCompressedSignedInteger(point.StartColumn - last.StartColumn);
            }
            else
            {
                writer.WriteCompressedInteger(point.StartLine);
                writer.WriteCompressedInteger(point.StartColumn);
            }
            previous = point;
        }
        return _builder.GetOrAddBlob(writer);
    }

    /// <summary>Порядок добавлений из <c>MetadataWriter.AddDocument</c>.</summary>
    /// <param name="last">До какой строки таблицы.</param>
    private void AddDocuments(int last)
    {
        while (_documents.Count < last)
        {
            var handle = MetadataTokens.DocumentHandle(_documents.Count + 1);
            var document = _reader.GetDocument(handle);
            var source = SourceOf(handle);
            var name = (BlobHandle)_builder.GetOrAddDocumentName(_changes.Path(_reader.GetString(document.Name)));
            var hash = document.Hash.IsNil ? default : source is not null ? _builder.GetOrAddBlob(source.Checksum) : _builder.GetOrAddBlob(_reader.GetBlobBytes(document.Hash));
            var text = InfoOf(handle).Where(info => KindOf(info.Row) == PortableCustomDebugInfoKinds.EmbeddedSource).Select(info => info.Row.Value).FirstOrDefault();
            _documents.Add((name, hash, text.IsNil ? default : source is not null ? _builder.GetOrAddBlob(source.Embedded) : _builder.GetOrAddBlob(_reader.GetBlobBytes(text))));
        }
    }

    /// <summary>Родитель добавляется раньше вложенного, и строки таблицы идут в порядке добавления.</summary>
    private void AddImports(int last)
    {
        while (_imports.Count < last)
            _imports.Add(MoveImports(_reader.GetImportScope(MetadataTokens.ImportScopeHandle(_imports.Count + 1)).ImportsBlob));
    }

    /// <summary>Импорты хранят смещения строк в куче, а строки добавлены прямо перед ними.</summary>
    private BlobHandle MoveImports(BlobHandle handle)
    {
        var old = _reader.GetBlobReader(handle);
        var moved = new BlobBuilder();
        void Text()
        {
            var text = old.ReadBlobHandle();
            moved.WriteCompressedInteger(text.IsNil ? 0 : MetadataTokens.GetHeapOffset(_builder.GetOrAddBlob(_reader.GetBlobBytes(text))));
        }
        void Number() => moved.WriteCompressedInteger(old.ReadCompressedInteger());

        while (old.RemainingBytes > 0)
        {
            var kind = (ImportDefinitionKind)old.ReadByte();
            moved.WriteByte((byte)kind);
            switch (kind)
            {
                case ImportDefinitionKind.ImportNamespace or ImportDefinitionKind.ImportAssemblyReferenceAlias:
                    Text();
                    break;
                case ImportDefinitionKind.ImportAssemblyNamespace:
                    Number();
                    Text();
                    break;
                case ImportDefinitionKind.ImportType:
                    Number();
                    break;
                case ImportDefinitionKind.ImportXmlNamespace or ImportDefinitionKind.AliasNamespace:
                    Text();
                    Text();
                    break;
                case ImportDefinitionKind.AliasAssemblyReference or ImportDefinitionKind.AliasType:
                    Text();
                    Number();
                    break;
                case ImportDefinitionKind.AliasAssemblyNamespace:
                    Text();
                    Number();
                    Text();
                    break;
                default:
                    throw new NotMovableException("неизвестный импорт в PDB");
            }
        }
        return _builder.GetOrAddBlob(moved);
    }

    /// <summary>Отметки сборок других проектов решения. Формат описан в <c>MetadataWriter.EmbedMetadataReferenceInformation</c>.</summary>
    private byte[] MoveReferences(BlobHandle handle)
    {
        var content = _reader.GetBlobBytes(handle);
        if (_changes.References.Count == 0)
            return content;
        var position = 0;
        while (position < content.Length)
        {
            for (var text = 0; text < 2; text++)
                position += content.AsSpan(position).IndexOf((byte)0) + 1;
            var entry = content.AsSpan(position + 1, 24);
            var stamp = new ReferenceStamp(BitConverter.ToInt32(entry), BitConverter.ToInt32(entry[4..]), new Guid(entry[8..]));
            if (_changes.References.TryGetValue(stamp, out var moved))
            {
                BitConverter.TryWriteBytes(entry, moved.Time);
                BitConverter.TryWriteBytes(entry[4..], moved.Size);
                moved.Mvid.TryWriteBytes(entry[8..]);
            }
            position += 25;
        }
        return content;
    }

    private StringHandle Text(StringHandle handle) => handle.IsNil ? default : _builder.GetOrAddString(_reader.GetString(handle));

    private GuidHandle Id(GuidHandle handle) => handle.IsNil ? default : _builder.GetOrAddGuid(_reader.GetGuid(handle));

    private void CopyTables()
    {
        foreach (var handle in _reader.Documents)
        {
            var (row, moved) = (_reader.GetDocument(handle), _documents[MetadataTokens.GetRowNumber(handle) - 1]);
            _builder.AddDocument(moved.Name, Id(row.HashAlgorithm), moved.Hash, Id(row.Language));
        }
        foreach (var handle in _reader.MethodDebugInformation)
        {
            var row = _reader.GetMethodDebugInformation(handle);
            _builder.AddMethodDebugInformation(row.Document, _points[handle]);
            if (row.GetStateMachineKickoffMethod() is { IsNil: false } kickoff)
                _builder.AddStateMachineMethod(handle.ToDefinitionHandle(), kickoff);
        }
        foreach (var handle in _reader.LocalScopes)
        {
            var row = _reader.GetLocalScope(handle);
            _builder.AddLocalScope(row.Method, row.ImportScope, FirstVariableOf(handle), FirstConstantOf(handle), row.StartOffset, row.Length);
        }
        foreach (var handle in _reader.LocalVariables)
        {
            var row = _reader.GetLocalVariable(handle);
            _builder.AddLocalVariable(row.Attributes, row.Index, Text(row.Name));
        }
        foreach (var handle in _reader.LocalConstants)
        {
            var row = _reader.GetLocalConstant(handle);
            _builder.AddLocalConstant(Text(row.Name), _constants[handle]);
        }
        foreach (var handle in _reader.ImportScopes)
        {
            var row = _reader.GetImportScope(handle);
            _builder.AddImportScope(row.Parent, _imports[MetadataTokens.GetRowNumber(handle) - 1]);
        }
        foreach (var handle in _reader.CustomDebugInformation)
        {
            var row = _reader.GetCustomDebugInformation(handle);
            var isSource = row.Parent.Kind == HandleKind.Document && KindOf(row) == PortableCustomDebugInfoKinds.EmbeddedSource;
            _builder.AddCustomDebugInformation(row.Parent, Id(row.Kind), isSource ? _documents[MetadataTokens.GetRowNumber(row.Parent) - 1].Embedded
                : _custom.TryGetValue(handle, out var value) ? value : throw new NotMovableException("неизвестная запись PDB"));
        }
    }

    // Начала списков переменных и констант читатель отдаёт только вместе со списками. У пустого списка начало — там, где следующий.
    private int _nextVariable = 1, _nextConstant = 1;

    private LocalVariableHandle FirstVariableOf(LocalScopeHandle scope)
    {
        var first = MetadataTokens.LocalVariableHandle(_nextVariable);
        _nextVariable += _reader.GetLocalScope(scope).GetLocalVariables().Count;
        return first;
    }

    private LocalConstantHandle FirstConstantOf(LocalScopeHandle scope)
    {
        var first = MetadataTokens.LocalConstantHandle(_nextConstant);
        _nextConstant += _reader.GetLocalScope(scope).GetLocalConstants().Count;
        return first;
    }
}
