using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>Компиляция одного проекта: аргументы csc, все его входы на диске и то, что он пишет.</summary>
/// <param name="IsOurs">Компилировал наш компилятор, и команду можно повторить без MSBuild.</param>
internal sealed record Compilation(string Project, string Directory, string[] Args, bool IsOurs, string[] Inputs, string[] Outputs, string Assembly, string Reference);

/// <summary>Всё, что движок помнит об одной сборке одного worktree.</summary>
internal sealed class BuildRecord
{
    /// <summary>Всё, что пишет компилятор, и копии этого.</summary>
    public HashSet<string> Compiled()
    {
        var copies = Copies.Concat(ReferenceCopies).ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(Compilations.SelectMany(one => one.Outputs));
        while (queue.TryDequeue(out var path))
            if (found.Add(path))
                foreach (var copy in copies[path])
                    queue.Enqueue(copy);
        return found;
    }

    private const int Format = 14;

    public required string Root { get; init; }

    /// <summary>Коммит, с которым собирали. Пусто: неизвестен.</summary>
    public required string Commit { get; init; }

    /// <summary>Полное имя ветки или HEAD, если её не было.</summary>
    public required string Branch { get; set; }

    /// <summary>Незнакомые задачи, которые могли спросить у git имя ветки.</summary>
    public required string[] GitReaders { get; init; }

    public required Facts Facts { get; init; }
    public required Compilation[] Compilations { get; init; }

    /// <summary>Копии, которые к концу сборки были на месте и совпадали с источником.</summary>
    public required (string From, string To)[] Copies { get; init; }

    public required (string From, string To)[] ReferenceCopies { get; init; }
    public required Dictionary<string, string> Readers { get; init; }
    public required string[] Uncertain { get; init; }

    /// <summary>Незнакомые задачи, которые работали отдельно: они читали только то, что открывал их процесс.</summary>
    public required string[] Isolated { get; init; }

    /// <summary>В результат могло попасть имя ветки.</summary>
    public required bool KnowsBranch { get; init; }

    /// <summary>Значения, где путь или коммит спрятан хешем.</summary>
    public required HostHash[] Hashes { get; init; }

    /// <summary>Почему результаты могут зависеть от пути так, что по ним этого не видно.</summary>
    public required string[] Hiding { get; init; }

    /// <summary>Что сделать со сборкой после компиляции.</summary>
    public required HostStep[] Steps { get; init; }

    public required HashSet<string> Imports { get; init; }
    public required BuiltProject[] Projects { get; init; }
    public required string[] Messages { get; init; }

    /// <summary>Что dotnet build печатает и тогда, когда делать нечего.</summary>
    public required HostLine[] Said { get; init; }

    /// <summary>
    /// Прежние результаты, к которым эта сборка не обращалась. Либо их источника больше нет, либо программа пишет их, не объявляя:
    /// отличить одно от другого может только сборка с пустого места.
    /// </summary>
    public string[] Leftovers { get; set; } = [];

    /// <summary>Такие же файлы, которые сборка с пустого места сделала снова.</summary>
    public string[] Undeclared { get; set; } = [];

    /// <summary>Файлы, без которых незнакомые цели выполнятся, а не сочтут себя свежими: скопированное такой целью иначе не отличить от брошенного.</summary>
    public string[] Markers { get; init; } = [];

    /// <summary>Программы, за которыми проследить нельзя: их чтения и записи неизвестны, поэтому запись годится только перед целями.</summary>
    public string[] Opaque { get; init; } = [];

    public bool IsOpaque => Opaque.Length > 0;

    public string OpaqueReason => $"it is not known what this program reads: {string.Join(", ", Opaque.Take(3))}";

    public Checks Checks { get; init; } = new();

    /// <summary>Границы проектов решения для частичного перезапуска целей.</summary>
    public HostScope[] Scopes { get; init; } = [];

    /// <summary>Содержимое результатов, которое можно вернуть. Пусто: вернуть нельзя.</summary>
    public KeptFile[] Kept { get; set; } = [];

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var draft = $"{path}.{Environment.ProcessId}";
        using (var writer = new BinaryWriter(new BufferedStream(File.Create(draft), 1 << 20)))
        {
            void Strings(IReadOnlyCollection<string> values)
            {
                writer.Write(values.Count);
                foreach (var value in values)
                    writer.Write(value);
            }
            void Pairs(IReadOnlyCollection<(string, string)> pairs)
            {
                writer.Write(pairs.Count);
                foreach (var (from, to) in pairs)
                {
                    writer.Write(from);
                    writer.Write(to);
                }
            }
            writer.Write(Format);
            Strings([Root, Commit, Branch]);
            Strings(GitReaders);
            Facts.Write(writer);
            writer.Write(Compilations.Length);
            foreach (var one in Compilations)
            {
                writer.Write(one.IsOurs);
                Strings([one.Project, one.Directory, one.Assembly, one.Reference]);
                Strings(one.Args);
                Strings(one.Inputs);
                Strings(one.Outputs);
            }
            Pairs(Copies);
            Pairs(ReferenceCopies);
            Pairs([.. Readers.Select(pair => (pair.Key, pair.Value))]);
            Strings(Uncertain);
            Strings(Isolated);
            writer.Write(KnowsBranch);
            Strings(Imports);
            writer.Write(Hashes.Length);
            foreach (var hash in Hashes)
            {
                writer.Write(hash.IgnoresCase);
                Strings([hash.Kind, hash.Value]);
                Strings(hash.Items);
            }
            Strings(Hiding);
            writer.Write(Steps.Length);
            foreach (var step in Steps)
            {
                Strings([step.Project, step.Task, step.Assembly, step.Target]);
                writer.Write(step.Parameters.Length);
                foreach (var parameter in step.Parameters)
                    Strings(parameter);
            }
            writer.Write(Projects.Length);
            foreach (var project in Projects)
                Strings([project.Project, project.Framework, project.OutputDirectory, project.Assembly]);
            Strings(Messages);
            writer.Write(Said.Length);
            foreach (var line in Said)
            {
                writer.Write(line.Text);
                writer.Write(line.IsWarning);
            }
            Strings(Leftovers);
            Strings(Undeclared);
            Strings(Markers);
            Strings(Opaque);
            foreach (var list in new[] { Checks.Always, Checks.RepeatedProjects, Checks.Elsewhere, Checks.Marks, Checks.Timed, Checks.Settled, [Checks.Day] })
                Strings(list);
            writer.Write(Scopes.Length);
            foreach (var scope in Scopes)
            {
                writer.Write(scope.Project);
                Strings(scope.Imports);
                Strings(scope.References);
                Strings(scope.Outputs);
                Strings(scope.TouchedFiles);
                Strings(scope.TouchedFolders);
            }
            writer.Write(Kept.Length);
            foreach (var file in Kept)
            {
                writer.Write(file.Path);
                writer.Write(file.Hash);
                writer.Write(file.Mode);
                writer.Write(file.Written);
                writer.Write(file.Source);
            }
            writer.Write(Format);
        }
        File.Move(draft, path, overwrite: true);
    }

    /// <summary>null: записи нет или она не дочитывается до конца.</summary>
    public static BuildRecord? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var reader = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 20));
            string[] Strings()
            {
                var values = new string[reader.ReadInt32()];
                for (var i = 0; i < values.Length; i++)
                    values[i] = reader.ReadString();
                return values;
            }
            (string, string)[] Pairs()
            {
                var values = new (string, string)[reader.ReadInt32()];
                for (var i = 0; i < values.Length; i++)
                    values[i] = (reader.ReadString(), reader.ReadString());
                return values;
            }
            if (reader.ReadInt32() != Format)
                return null;
            var place = Strings();
            var gitReaders = Strings();
            var facts = Facts.Read(reader);
            var compilations = new Compilation[reader.ReadInt32()];
            for (var i = 0; i < compilations.Length; i++)
            {
                var isOurs = reader.ReadBoolean();
                var names = Strings();
                compilations[i] = new Compilation(names[0], names[1], Strings(), isOurs, Strings(), Strings(), names[2], names[3]);
            }
            var (copies, references, readers) = (Pairs(), Pairs(), Pairs());
            var (uncertain, isolated, knowsBranch, imports) = (Strings(), Strings(), reader.ReadBoolean(), Strings());
            var hashes = new HostHash[reader.ReadInt32()];
            for (var i = 0; i < hashes.Length; i++)
                hashes[i] = reader.ReadBoolean() is var ignoresCase && Strings() is var parts ? new HostHash(parts[0], ignoresCase, Strings(), parts[1]) : null!;
            var hiding = Strings();
            var steps = new HostStep[reader.ReadInt32()];
            for (var i = 0; i < steps.Length; i++)
            {
                var names = Strings();
                var parameters = new string[reader.ReadInt32()][];
                for (var k = 0; k < parameters.Length; k++)
                    parameters[k] = Strings();
                steps[i] = new HostStep(names[0], names[1], names[2], names[3], parameters);
            }
            var projects = new BuiltProject[reader.ReadInt32()];
            for (var i = 0; i < projects.Length; i++)
                projects[i] = Strings() is var names ? new BuiltProject(names[0], names[1], names[2], names[3]) : null!;
            var messages = Strings();
            var said = new HostLine[reader.ReadInt32()];
            for (var i = 0; i < said.Length; i++)
                said[i] = new HostLine(reader.ReadString(), reader.ReadBoolean());
            var (leftovers, undeclared, markers, opaque) = (Strings(), Strings(), Strings(), Strings());
            var checks = new Checks { Always = Strings(), RepeatedProjects = Strings(), Elsewhere = Strings(), Marks = Strings(), Timed = Strings(), Settled = Strings(), Day = Strings()[0] };
            var scopes = new HostScope[reader.ReadInt32()];
            for (var i = 0; i < scopes.Length; i++)
                scopes[i] = new HostScope(reader.ReadString(), Strings(), Strings(), Strings(), Strings(), Strings());
            var kept = new KeptFile[reader.ReadInt32()];
            for (var i = 0; i < kept.Length; i++)
                kept[i] = new KeptFile(reader.ReadString(), reader.ReadString(), reader.ReadInt32(), reader.ReadInt64(), reader.ReadString());
            return reader.ReadInt32() != Format ? null : new BuildRecord
            {
                Root = place[0], Commit = place[1], Branch = place[2], GitReaders = gitReaders, Facts = facts, Compilations = compilations, Copies = copies, ReferenceCopies = references, Readers = readers.ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal),
                Uncertain = uncertain, Isolated = isolated, KnowsBranch = knowsBranch, Hashes = hashes, Hiding = hiding, Steps = steps, Imports = new(imports, StringComparer.Ordinal), Projects = projects, Messages = messages, Said = said, Leftovers = leftovers, Undeclared = undeclared, Markers = markers, Opaque = opaque, Checks = checks, Scopes = scopes, Kept = kept,
            };
        }
        catch (Exception e) when (e is IOException or FormatException or OverflowException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }
}
