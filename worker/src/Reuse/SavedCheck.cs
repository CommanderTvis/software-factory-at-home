using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Reuse;

/// <summary>
/// Проверенный корень в виде байтов: диагностики, записи зависимостей и тексты созданных файлов. Символов здесь нет, их
/// восстанавливает компиляция. Диагностика, которую нельзя восстановить в точности, делает запись невозможной.
/// </summary>
internal static class SavedCheck
{
    private enum Kind : byte
    {
        Ordinary,
        Syntax,
        Xml,
        Obsolete,
    }

    /// <summary>false, если корень не записать. Уже записанное тогда нужно выбросить.</summary>
    public static bool TryWrite(BinaryWriter writer, RootCheck root, int sources)
    {
        var trees = root.Compilation.SyntaxTrees;
        writer.Write(trees.Length - sources);
        foreach (var tree in trees.Skip(sources))
        {
            var text = tree.GetText();
            writer.Write(tree.FilePath);
            writer.Write(text.ToString());
            writer.Write((int)text.ChecksumAlgorithm);
            // Созданный файл в другой кодировке встречается редко, а имя кодировки не говорит о ней всего.
            if (text.Encoding is not (null or UTF8Encoding))
                return false;
            writer.Write(text.Encoding is null ? 0 : text.Encoding.Preamble.IsEmpty ? 1 : 2);
        }

        var files = new Dictionary<SyntaxTree, int>();
        foreach (var tree in trees)
            files.Add(tree, files.Count);
        foreach (var stage in (ImmutableArray<Diagnostic>[])[root.Raw.Parsed, root.Raw.Declared, root.Raw.Bodies, root.Raw.Imports, root.Raw.Documentation])
        {
            writer.Write(stage.Length);
            foreach (var diagnostic in stage)
            {
                if (!TryWrite(writer, diagnostic, files))
                    return false;
            }
        }
        writer.Write(root.Unshared.Length);
        foreach (var tree in root.Unshared)
            writer.Write(files[tree]);

        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        using var traces = new MemoryStream();
        using (var output = new BinaryWriter(traces, Encoding.UTF8, leaveOpen: true))
        {
            Write(output, root.Declarations, names, files);
            output.Write(root.Traces.Count);
            foreach (var (tree, trace) in root.Traces)
            {
                output.Write(files[tree]);
                Write(output, trace, names, files);
            }
        }
        writer.Write(names.Count);
        foreach (var name in names.Keys)
            writer.Write(name);
        writer.Write(traces.GetBuffer().AsSpan(0, (int)traces.Length));
        return true;
    }

    /// <param name="input">Компиляция исходников корня без созданных файлов.</param>
    public static RootCheck Read(BinaryReader reader, CSharpCompilation input, CSharpParseOptions parse, CancellationToken cancellationToken)
    {
        var generated = new SyntaxTree[reader.ReadInt32()];
        for (var i = 0; i < generated.Length; i++)
        {
            var (path, content, algorithm, encoding) = (reader.ReadString(), reader.ReadString(), (SourceHashAlgorithm)reader.ReadInt32(), reader.ReadInt32());
            generated[i] = SyntaxFactory.ParseSyntaxTree(
                SourceText.From(content, encoding == 0 ? null : new UTF8Encoding(encoding == 2), algorithm), parse, path, cancellationToken);
        }
        var compilation = generated.Length == 0 ? input : input.AddSyntaxTrees(generated);
        var trees = compilation.SyntaxTrees;
        var stages = new ImmutableArray<Diagnostic>[5];
        for (var i = 0; i < stages.Length; i++)
        {
            var stage = new Diagnostic[reader.ReadInt32()];
            for (var j = 0; j < stage.Length; j++)
                stage[j] = ReadDiagnostic(reader, trees);
            stages[i] = ImmutableArray.Create(stage);
        }
        var unshared = new SyntaxTree[reader.ReadInt32()];
        for (var i = 0; i < unshared.Length; i++)
            unshared[i] = trees[reader.ReadInt32()];

        var names = new string[reader.ReadInt32()];
        for (var i = 0; i < names.Length; i++)
            names[i] = reader.ReadString();
        var declarations = ReadTrace(reader, names, trees);
        var traces = ImmutableDictionary.CreateBuilder<SyntaxTree, FileTrace>();
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            var tree = trees[reader.ReadInt32()];
            traces.Add(tree, ReadTrace(reader, names, trees));
        }
        return RootCheck.Restore(
            compilation, new RawDiagnostics(stages[0], stages[1], stages[2], stages[3], stages[4]), traces.ToImmutable(), declarations, ImmutableArray.Create(unshared));
    }

    private static void Write(BinaryWriter writer, FileTrace trace, Dictionary<string, int> names, Dictionary<SyntaxTree, int> files)
    {
        WriteNames(trace.Names);
        WriteNames(trace.Enumerated);
        writer.Write7BitEncodedInt(trace.Fields.Count);
        foreach (var (key, access) in trace.Fields)
        {
            writer.Write7BitEncodedInt(Index(key));
            writer.Write((byte)((access.Read ? 1 : 0) | (access.Written ? 2 : 0)));
            writer.Write7BitEncodedInt(access.Owner is { } owner && files.TryGetValue(owner, out var file) ? file + 1 : 0);
        }

        void WriteNames(HashSet<string> values)
        {
            writer.Write7BitEncodedInt(values.Count);
            foreach (var value in values)
                writer.Write7BitEncodedInt(Index(value));
        }

        int Index(string name)
        {
            if (!names.TryGetValue(name, out var index))
                names[name] = index = names.Count;
            return index;
        }
    }

    private static FileTrace ReadTrace(BinaryReader reader, string[] names, ImmutableArray<SyntaxTree> trees)
    {
        var trace = new FileTrace();
        ReadNames(trace.Names);
        ReadNames(trace.Enumerated);
        for (var count = reader.Read7BitEncodedInt(); count > 0; count--)
        {
            var (key, flags, owner) = (names[reader.Read7BitEncodedInt()], reader.ReadByte(), reader.Read7BitEncodedInt());
            trace.Fields[key] = new FieldAccess((flags & 1) != 0, (flags & 2) != 0, owner == 0 ? null : trees[owner - 1]);
        }
        return trace;

        void ReadNames(HashSet<string> values)
        {
            var count = reader.Read7BitEncodedInt();
            values.EnsureCapacity(count);
            for (; count > 0; count--)
                values.Add(names[reader.Read7BitEncodedInt()]);
        }
    }

    private static bool TryWrite(BinaryWriter writer, Diagnostic diagnostic, Dictionary<SyntaxTree, int> files)
    {
        if (diagnostic is not DiagnosticWithInfo { Info: var info, IsSuppressed: false } || Restored(info) is not var (kind, extra, arguments, copy)
            || !Same(diagnostic, new CSDiagnostic(copy, diagnostic.Location)))
            return false;
        writer.Write((byte)kind);
        writer.Write(info.Code);
        writer.Write((byte)info.Severity);
        writer.Write(extra.Length);
        foreach (var value in extra)
        {
            writer.Write(value is not null);
            if (value is not null)
                writer.Write(value);
        }
        writer.Write(arguments.Length);
        foreach (var argument in arguments)
            writer.Write((string)argument);
        if (!TryWrite(writer, diagnostic.Location, files))
            return false;
        writer.Write(info.AdditionalLocations.Count);
        return info.AdditionalLocations.All(location => TryWrite(writer, location, files));
    }

    private static bool TryWrite(BinaryWriter writer, Location location, Dictionary<SyntaxTree, int> files)
    {
        if (location.Kind == LocationKind.None)
        {
            writer.Write(-1);
            return true;
        }
        if (location is not SourceLocation { SourceTree: { } tree } || !files.TryGetValue(tree, out var file))
            return false;
        writer.Write(file);
        writer.Write(location.SourceSpan.Start);
        writer.Write(location.SourceSpan.Length);
        return true;
    }

    private static Diagnostic ReadDiagnostic(BinaryReader reader, ImmutableArray<SyntaxTree> trees)
    {
        var (kind, code, severity) = ((Kind)reader.ReadByte(), reader.ReadInt32(), (DiagnosticSeverity)reader.ReadByte());
        var extra = new string?[reader.ReadInt32()];
        for (var i = 0; i < extra.Length; i++)
            extra[i] = reader.ReadBoolean() ? reader.ReadString() : null;
        var arguments = new object[reader.ReadInt32()];
        for (var i = 0; i < arguments.Length; i++)
            arguments[i] = reader.ReadString();
        var location = ReadLocation(reader, trees);
        var additional = new Location[reader.ReadInt32()];
        for (var i = 0; i < additional.Length; i++)
            additional[i] = ReadLocation(reader, trees);
        return new CSDiagnostic(Create(kind, code, severity, extra, arguments, ImmutableArray.Create(additional)), location);
    }

    private static Location ReadLocation(BinaryReader reader, ImmutableArray<SyntaxTree> trees) =>
        reader.ReadInt32() is >= 0 and var file ? new SourceLocation(trees[file], new TextSpan(reader.ReadInt32(), reader.ReadInt32())) : Location.None;

    /// <summary>То же сообщение, в котором символы заменены своими именами.</summary>
    private static (Kind Kind, string?[] Extra, object[] Arguments, DiagnosticInfo Copy)? Restored(DiagnosticInfo info)
    {
        (Kind, string?[])? shape = info switch
        {
            CSDiagnosticInfo => (Kind.Ordinary, []),
            XmlSyntaxDiagnosticInfo xml => (Kind.Xml, [((int)Hidden.XmlError(xml)).ToString(CultureInfo.InvariantCulture)]),
            CustomObsoleteDiagnosticInfo { Data: var data } => (Kind.Obsolete,
                [((int)data.Kind).ToString(CultureInfo.InvariantCulture), data.Message, data.IsError ? "1" : "", data.DiagnosticId, data.UrlFormat]),
            _ when info.GetType() == typeof(SyntaxDiagnosticInfo) => (Kind.Syntax, []),
            // Сообщение без символов компилятор иногда создаёт прямо базовым типом, текст у него тот же.
            _ when info.GetType() == typeof(DiagnosticInfo) || info.GetType() == typeof(DiagnosticInfoWithSymbols) => (Kind.Ordinary, []),
            _ => null,
        };
        if (shape is not var (kind, extra))
            return null;
        var culture = CultureInfo.CurrentUICulture;
        object[] arguments = [.. (Hidden.Arguments(info, culture) ?? []).Select(argument => argument switch
        {
            string text => text,
            IFormattable value => value.ToString(null, culture),
            _ => argument?.ToString() ?? "",
        })];
        return (kind, extra, arguments, Create(kind, info.Code, info.Severity, extra, arguments, [.. info.AdditionalLocations]));
    }

    private static DiagnosticInfo Create(Kind kind, int code, DiagnosticSeverity severity, string?[] extra, object[] arguments, ImmutableArray<Location> additional)
    {
        DiagnosticInfo info = kind switch
        {
            Kind.Syntax => new SyntaxDiagnosticInfo((ErrorCode)code, arguments),
            Kind.Xml => new XmlSyntaxDiagnosticInfo((XmlParseErrorCode)int.Parse(extra[0]!, CultureInfo.InvariantCulture), arguments),
            Kind.Obsolete => new CustomObsoleteDiagnosticInfo(MessageProvider.Instance, code, new ObsoleteAttributeData(
                (ObsoleteAttributeKind)int.Parse(extra[0]!, CultureInfo.InvariantCulture), extra[1], extra[2] == "1", extra[3], extra[4]), arguments),
            _ => new CSDiagnosticInfo((ErrorCode)code, arguments, [], additional),
        };
        return info.Severity == severity ? info : info.GetInstanceWithSeverity(severity);
    }

    private static bool Same(Diagnostic a, Diagnostic b)
    {
        var culture = CultureInfo.CurrentUICulture;
        return a.Id == b.Id && a.Code == b.Code && a.Severity == b.Severity && a.DefaultSeverity == b.DefaultSeverity && a.WarningLevel == b.WarningLevel
            && a.Category == b.Category && a.GetMessage(culture) == b.GetMessage(culture) && a.ToString() == b.ToString()
            && a.AdditionalLocations.SequenceEqual(b.AdditionalLocations) && a.Properties.SequenceEqual(b.Properties);
    }
}
