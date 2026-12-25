using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Sfah.Worker;

/// <summary>
/// Загружает анализаторы и генераторы из копий, адресованных содержимым. Файлы worktree не блокируются,
/// а одинаковый набор сборок в разных worktree загружается в процесс один раз.
/// </summary>
internal sealed class AnalyzerStore(string directory, FileHashes hashes)
{
    private readonly ConcurrentDictionary<string, Lazy<AnalyzerAssemblyLoader>> _loaders = new();

    /// <summary>Для компиляции, которой анализаторы не нужны.</summary>
    public static StoredLoader Nothing => new(new AnalyzerAssemblyLoader(
        pathResolvers: [], assemblyResolvers: [AnalyzerAssemblyLoader.DiskAnalyzerAssemblyResolver], compilerLoadContext: null), []);

    public StoredLoader GetLoader(IEnumerable<string> analyzerPaths)
    {
        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        // Сборки из одной папки Roslyn загружает в один контекст, поэтому папка копируется как целое.
        foreach (var group in analyzerPaths.Where(File.Exists).Distinct(StringComparer.Ordinal).GroupBy(p => Path.GetDirectoryName(p)!))
        {
            var files = group.Order(StringComparer.Ordinal).ToArray();
            var target = Path.Combine(directory, Digest(files.Select(f => Path.GetFileName(f) + ":" + hashes.Get(f).Hash)));
            foreach (var file in files)
            {
                stored[file] = Path.Combine(target, Path.GetFileName(file));
                CopyOnce(file, stored[file]);
                CopySatellites(file, target);
                // По PDB исключение анализатора называет файл и строку, как у csc.
                if (Path.ChangeExtension(file, ".pdb") is var symbols && File.Exists(symbols))
                    CopyOnce(symbols, Path.ChangeExtension(stored[file], ".pdb"));
            }
        }

        var loader = _loaders.GetOrAdd(Digest(stored.Values.Order(StringComparer.Ordinal)), _ => new(() => new AnalyzerAssemblyLoader(
            pathResolvers: [], assemblyResolvers: [AnalyzerAssemblyLoader.DiskAnalyzerAssemblyResolver], compilerLoadContext: null)));
        return new StoredLoader(loader.Value, stored);
    }

    /// <summary>Набор анализаторов по содержимому и порядку.</summary>
    public string GetIdentity(IEnumerable<string> analyzerPaths) =>
        Digest(analyzerPaths.Select(path => Path.GetFileName(path) + ":" + (File.Exists(path) ? hashes.Get(path).Hash : "")));

    /// <summary>Копирует сборку в хранилище. Путь зависит только от содержимого и одинаков для всех worktree.</summary>
    public string Store(string path)
    {
        var target = Path.Combine(directory, Digest([Path.GetFileName(path) + ":" + hashes.Get(path).Hash]), Path.GetFileName(path));
        CopyOnce(path, target);
        return target;
    }

    private static string Digest(IEnumerable<string> parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32];

    private static void CopySatellites(string file, string target)
    {
        var name = Path.ChangeExtension(Path.GetFileName(file), ".resources.dll");
        for (var culture = CultureInfo.CurrentUICulture; !culture.Equals(CultureInfo.InvariantCulture); culture = culture.Parent)
        {
            var satellite = Path.Combine(Path.GetDirectoryName(file)!, culture.Name, name);
            if (File.Exists(satellite))
                CopyOnce(satellite, Path.Combine(target, culture.Name, name));
        }
    }

    private static void CopyOnce(string source, string target)
    {
        if (File.Exists(target))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var partial = $"{target}.{Guid.NewGuid():N}";
        File.Copy(source, partial);
        try
        {
            File.Move(partial, target, overwrite: true);
        }
        // Windows не заменяет загруженный файл. Значит, другая проверка скопировала его раньше, и годится он, только если содержимое то же.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var isSame = File.Exists(target) && SameContent(partial, target);
            File.Delete(partial);
            if (!isSame)
                throw;
        }
    }

    private static bool SameContent(string a, string b)
    {
        using var first = Open(a);
        using var second = Open(b);
        return first.Length == second.Length && SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));

        static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    public sealed class StoredLoader(AnalyzerAssemblyLoader inner, Dictionary<string, string> stored) : IAnalyzerAssemblyLoader
    {
        /// <summary>Сообщение о загрузке с путём из командной строки: в тексте исключения стоит путь копии.</summary>
        public DiagnosticInfo Restore(DiagnosticInfo info, CommonMessageProvider provider, Func<string, string> relocate)
        {
            var original = info.Arguments.OfType<string>().FirstOrDefault(stored.ContainsKey);
            string Restored(string text) => relocate(original is null
                ? text : text.Replace(Path.GetDirectoryName(stored[original])!, Path.GetDirectoryName(original), StringComparison.Ordinal));
            return new DiagnosticInfo(provider, info.Code, [.. info.Arguments.Select(argument => argument is string text ? Restored(text) : argument)]);
        }

        private string Resolve(string path) => stored.GetValueOrDefault(path, path);

        public void AddDependencyLocation(string fullPath) => inner.AddDependencyLocation(Resolve(fullPath));

        public Assembly LoadFromPath(string fullPath) => inner.LoadFromPath(Resolve(fullPath));
    }
}
