using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>
/// Сколько памяти занимает проект, которому генераторы дописывают огромные файлы. По числу исходников этого не видно, и несколько
/// таких проектов сразу не помещаются в бюджет: сборщик мусора отнимает тогда почти всё время.
/// </summary>
internal sealed class Weights(string directory)
{
    /// <summary>Знаков в обычном файле.</summary>
    private const long FileLength = 5_000;

    /// <summary>При такой доле пауз памяти уже не хватает.</summary>
    private const double Heavy = 0.25;

    private readonly ConcurrentDictionary<string, int> _known = new(StringComparer.Ordinal);

    /// <summary>Вес проекта в обычных файлах.</summary>
    public int Of(string output, int files) => Math.Max(files, _known.GetOrAdd(output, path =>
    {
        try
        {
            return File.Exists(PathOf(path)) && int.TryParse(File.ReadAllText(PathOf(path)), out var known) ? known : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }));

    /// <summary>
    /// Компиляция заканчивается, и в куче ещё лежит всё, что ей понадобилось. Если сборщик мусора отнял много времени, вес проекта — его доля
    /// в куче. Одного размера мало: в ней лежат и общие кэши.
    /// </summary>
    /// <param name="pauses">Доля времени компиляции, которую занял сборщик мусора.</param>
    /// <param name="heap">Вся куча.</param>
    /// <param name="running">Вес всех, кто сейчас компилируется, вместе с ним.</param>
    /// <param name="fileBytes">Сколько памяти приходится на обычный файл.</param>
    public void Learn(string output, CSharpCompilation compilation, double pauses, long heap, int running, long fileBytes)
    {
        var known = Of(output, 0);
        if (pauses < Heavy && known == 0)
            return;
        var length = compilation.SyntaxTrees.Sum(tree => (long)tree.Length) / FileLength;
        var weight = (int)Math.Min(int.MaxValue / 64, heap / fileBytes * Math.Min(1, (double)Math.Max(Of(output, 0), length) / Math.Max(1, running)));
        // Рядом мог идти проект тяжелее этого, и вес достался зря. Поэтому без тесноты он понемногу убывает.
        if (pauses < Heavy / 4)
            weight = known / 4 * 3;
        else if (pauses < Heavy || weight <= known * 5 / 4)
            return;
        _known[output] = weight;
        try
        {
            ResultCache.Publish(PathOf(output), partial => File.WriteAllText(partial, weight.ToString()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Следующий воркер узнает вес сам.
        }
    }

    private string PathOf(string output) => Path.Combine(directory, "weights", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(output)))[..32]);
}
