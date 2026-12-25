using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Sfah.Worker;

/// <summary>
/// Делит папки анализаторов на группы, которые ничего друг от друга не берут. Наборы у проектов почти всегда разные, но состоят
/// из одних и тех же папок: группа загружается и компилируется JIT один раз, а не заново для каждого набора.
/// Загрузчик Roslyn ищет зависимость сначала в папке сборки, а потом по имени во всех остальных папках набора. Поэтому папка,
/// которой не хватает сборки из другой, остаётся с ней в одной группе, и найдётся ровно то же, что нашёл бы csc.
/// </summary>
internal sealed class AnalyzerGroups
{
    /// <summary>Чем папка полезна другим и чего не хватает ей самой. Имена без учёта регистра, как в загрузчике Roslyn.</summary>
    private sealed record Folder(HashSet<string> Offered, HashSet<string> Missing);

    // Копии в хранилище названы по содержимому и не меняются.
    private readonly ConcurrentDictionary<string, Folder> _folders = new(StringComparer.Ordinal);

    /// <param name="folders">Папки хранилища и сборки в каждой.</param>
    /// <returns>Номер группы каждой папки.</returns>
    public int[] Split(IReadOnlyList<(string Path, string[] Files)> folders)
    {
        var known = folders.Select(folder => _folders.GetOrAdd(folder.Path, _ => Read(folder.Files))).ToArray();
        var groups = Enumerable.Range(0, known.Length).ToArray();
        for (var user = 0; user < known.Length; user++)
        {
            for (var source = 0; source < known.Length; source++)
            {
                if (groups[user] == groups[source] || !known[user].Missing.Overlaps(known[source].Offered))
                    continue;
                var (kept, merged) = (groups[user], groups[source]);
                for (var i = 0; i < groups.Length; i++)
                {
                    if (groups[i] == merged)
                        groups[i] = kept;
                }
            }
        }
        return groups;
    }

    private static Folder Read(string[] files)
    {
        var offered = files.Select(file => Path.GetFileNameWithoutExtension(file)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try
            {
                using var image = new PEReader(File.OpenRead(file));
                if (!image.HasMetadata)
                    continue;
                var metadata = image.GetMetadataReader();
                // Саму сборку загрузчик тоже ищет по имени, а файл может называться иначе.
                if (metadata.IsAssembly)
                    missing.Add(metadata.GetString(metadata.GetAssemblyDefinition().Name));
                foreach (var handle in metadata.AssemblyReferences)
                    missing.Add(metadata.GetString(metadata.GetAssemblyReference(handle).Name));
            }
            catch (BadImageFormatException)
            {
                // Такую сборку не загрузит и csc, и зависимостей у неё нет.
            }
        }
        missing.ExceptWith(offered);
        return new Folder(offered, missing);
    }
}
