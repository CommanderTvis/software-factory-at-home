using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>
/// Проекты, на которых воркер упал: переполненный стек или прерванный процесс поймать нельзя. Пока компиляция идёт, на диске лежит
/// отметка о ней. Отметки упавшего воркера демон переносит в <c>crashed</c>, и пока входы проекта прежние, его компилирует стоковый csc.
/// Если в момент падения шло несколько компиляций, виноватого не узнать, и к csc уходят все они: ответ от этого не меняется.
/// </summary>
internal sealed class DeadlyProjects(string cacheDirectory, string version, FileHashes hashes)
{
    private readonly string _running = Path.Combine(cacheDirectory, "running", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private readonly string _crashed = Path.Combine(cacheDirectory, "crashed");
    private long _number;

    /// <summary>
    /// Проект и содержимое его входов. У проверки, сборки и всех worktree имя одно: код, который уронил одну из них, уронит и другие.
    /// Только генератор из самого решения <c>dotnet build</c> собирает в каждом worktree в другой файл, и имя у таких проектов своё.
    /// </summary>
    public string Identify(CSharpCommandLineArguments parsed, Request request)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));

        Add(version);
        Add(parsed.CompilationName ?? parsed.OutputFileName ?? "");
        Add(parsed.ParseOptions.LanguageVersion.ToString());
        Add(string.Join(';', parsed.ParseOptions.PreprocessorSymbolNames.Order(StringComparer.Ordinal)));
        foreach (var file in parsed.SourceFiles.Concat(parsed.AdditionalFiles))
            AddContent(file.Path);
        foreach (var analyzer in parsed.AnalyzerReferences)
            AddContent(Path.GetFullPath(analyzer.FilePath, request.Cwd));
        // Ссылки на проекты решения у проверки и сборки разные, а новая версия пакета лежит по новому пути.
        foreach (var reference in parsed.MetadataReferences)
        {
            var path = Path.GetFullPath(reference.Reference, request.Cwd);
            if (!path.StartsWith(cacheDirectory, StringComparison.Ordinal) && (request.Root.Length == 0 || !path.StartsWith(request.Root, StringComparison.Ordinal)))
                Add(path);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void AddContent(string path)
        {
            try
            {
                Add(hashes.Get(path).Hash);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Add(path);
            }
        }
    }

    public bool Contains(string project) => File.Exists(Path.Combine(_crashed, project));

    /// <summary>Отмечает, что компиляция началась. Полученное освобождается, когда она закончится.</summary>
    public IDisposable Watch(string project)
    {
        var path = Path.Combine(_running, $"{project}.{Interlocked.Increment(ref _number)}");
        try
        {
            Directory.CreateDirectory(_running);
            File.WriteAllBytes(path, []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Без отметки падение повторится, но компилировать это не мешает.
        }
        return new Mark(path);
    }

    private sealed class Mark(string path) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Лишнюю отметку демон удалит вместе с воркером.
            }
        }
    }
}
