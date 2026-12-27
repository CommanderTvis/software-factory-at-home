using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Sfah.Publish;

/// <summary>Загружает генераторы и анализаторы. Как в компиляторе: у каждой папки свои зависимости, а Roslyn на всех один.</summary>
internal sealed class Analyzers : IAnalyzerAssemblyLoader
{
    private readonly ConcurrentDictionary<string, string> _places = new();
    private readonly ConcurrentDictionary<string, Folder> _folders = new();
    private readonly ConcurrentDictionary<string, Lazy<AnalyzerFileReference>> _references = new();

    /// <param name="path">Путь из команды компилятора.</param>
    /// <param name="place">Где лежит содержимое.</param>
    public AnalyzerFileReference Reference(string path, string place, ConcurrentBag<string> failures)
    {
        _places[path] = place;
        return _references.GetOrAdd(place, _ => new(() =>
        {
            var reference = new AnalyzerFileReference(place, this);
            _places[place] = path;
            reference.AnalyzerLoadFailed += (_, failure) =>
            {
                if (failure.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
                    failures.Add($"{Path.GetFileName(path)} did not load: {failure.Message}");
            };
            return reference;
        })).Value;
    }

    public void AddDependencyLocation(string fullPath)
    {
    }

    public Assembly LoadFromPath(string place)
    {
        var path = _places[place];
        return _folders.GetOrAdd(Path.GetDirectoryName(path)!, folder => new Folder(folder, _places)).LoadFromAssemblyPath(place);
    }

    private sealed class Folder(string folder, ConcurrentDictionary<string, string> places) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // Библиотеки компилятора и среды общие: своя копия Roslyn у генератора дала бы другие типы с теми же именами.
            try
            {
                return Default.LoadFromAssemblyName(name);
            }
            catch (IOException)
            {
                var path = Path.Combine(folder, name.CultureName ?? "", name.Name + ".dll");
                var place = places.GetValueOrDefault(path) ?? path;
                return File.Exists(place) ? LoadFromAssemblyPath(place) : null;
            }
        }
    }
}
