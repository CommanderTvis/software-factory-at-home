using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfah.Worker;

namespace Sfah.Analysis;

/// <summary>
/// Сохранённые ответы анализаторов. Ключ — всё, что видно анализаторам, кроме самих тел методов: настройки, ссылки, анализаторы и
/// скелеты файлов по порядку. Поэтому ответ общий для всех worktree, которые отличаются только телами, а чем именно — видно по хешам текстов.
/// </summary>
internal sealed class AnalysisCache(string directory, Later later)
{
    // Меняется вместе с форматом записи.
    private const string Format = "2";
    private const int Capacity = 256;

    private readonly Lock _guard = new();
    private readonly Dictionary<string, SavedAnalysis> _recent = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _inputs = new(StringComparer.Ordinal);

    public static Dictionary<SyntaxTree, int> Number(IEnumerable<SyntaxTree> trees) =>
        trees.Select((tree, index) => (tree, index)).ToDictionary(pair => pair.tree, pair => pair.index);

    /// <param name="inputs">Ключ всех входов, кроме исходников.</param>
    /// <param name="root">Корень worktree. В сохранённом вместо него стоит метка.</param>
    /// <param name="canShare">false, если анализаторы могли узнать, в каком они worktree: тогда ответ остаётся в нём.</param>
    /// <param name="isObserved">Прочитал ли кто-нибудь атрибут, которым отличаются ссылки разных worktree.</param>
    /// <param name="hasMoved">Изменились ли входы с тех пор, как посчитан ключ.</param>
    public Entry Open(string inputs, string root, bool canShare, Func<CSharpCompilation, bool> isObserved, Func<bool> hasMoved) =>
        new(this, Digest([Format, inputs, canShare ? "" : root]), root, isObserved, hasMoved);

    /// <summary>Ответы для одного набора входов.</summary>
    internal sealed class Entry(AnalysisCache owner, string inputs, string root, Func<CSharpCompilation, bool> isObserved, Func<bool> hasMoved)
    {
        /// <summary>Есть ли что искать. Без этого не стоит и запускать генераторы ради ключа.</summary>
        public bool IsKnown => owner.Contains(inputs);

        /// <param name="sources">Сколько файлов написал автор. За ними идут созданные.</param>
        public SavedAnalysis? Find(ImmutableArray<SyntaxTree> trees, int sources, CancellationToken cancellationToken) =>
            owner.Read(KeyOf(trees, sources, cancellationToken)) is { } saved && saved.Texts.Length == trees.Length
                ? saved.Move(text => WorktreeFiles.Move(text, ResultCache.RootMark, root)) : null;

        /// <returns>Верен ли этот ответ для этого worktree. Записать его на диск может и не получиться.</returns>
        public bool Store(SavedAnalysis saved, ImmutableArray<SyntaxTree> trees, int sources, CSharpCompilation compilation, CancellationToken cancellationToken)
        {
            if (isObserved(compilation) || hasMoved())
                return false;
            // Автор сам написал метку или путь: обратно их было бы не отличить.
            var portable = saved.Move(text => WorktreeFiles.Move(text, root, ResultCache.RootMark));
            if (saved.Reports.Any(report => report.Message.Contains(ResultCache.RootMark, StringComparison.Ordinal))
                || !portable.Move(text => WorktreeFiles.Move(text, ResultCache.RootMark, root)).Reports.Select(report => report.Message).SequenceEqual(saved.Reports.Select(report => report.Message)))
                return true;
            owner.Write(inputs, KeyOf(trees, sources, cancellationToken), portable with { Layouts = LayoutsOf(trees, sources) });
            return true;
        }

        private static Dictionary<int, GeneratedLayout> LayoutsOf(ImmutableArray<SyntaxTree> trees, int sources) =>
            Enumerable.Range(sources, trees.Length - sources).Select(index => (index, Layout: GeneratedLayout.Of(trees[index]))).Where(pair => pair.Layout is not null)
                .ToDictionary(pair => pair.index, pair => pair.Layout!);

        private string KeyOf(ImmutableArray<SyntaxTree> trees, int sources, CancellationToken cancellationToken)
        {
            var skeletons = trees.AsParallel().AsOrdered().WithCancellation(cancellationToken).Select((tree, index) =>
                Convert.ToHexString((index >= sources ? GeneratedLayout.Hash(tree) : null) ?? Skeleton.Hash(tree, cancellationToken))).ToArray();
            return Digest(trees.Select((tree, index) => WorktreeFiles.Move(tree.FilePath, root, ResultCache.RootMark) + "\n" + skeletons[index]).Prepend(inputs));
        }
    }

    public void Forget()
    {
        lock (_guard)
        {
            _recent.Clear();
            _order.Clear();
            _inputs.Clear();
        }
    }

    private bool Contains(string inputs)
    {
        lock (_guard)
        {
            if (_inputs.Contains(inputs))
                return true;
        }
        return File.Exists(PathOf(inputs));
    }

    private SavedAnalysis? Read(string key)
    {
        lock (_guard)
        {
            if (_recent.TryGetValue(key, out var known))
                return known;
        }
        try
        {
            if (!File.Exists(PathOf(key)) || JsonSerializer.Deserialize(File.ReadAllBytes(PathOf(key)), AnalysisJson.Default.SavedAnalysis) is not { } saved)
                return null;
            Keep(key, saved);
            return saved;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(string inputs, string key, SavedAnalysis saved)
    {
        lock (_guard)
            _inputs.Add(inputs);
        Keep(key, saved);
        later.Add(() =>
        {
            // К этому времени ответ мог смениться ещё раз.
            lock (_guard)
                saved = _recent.GetValueOrDefault(key, saved);
            try
            {
                ResultCache.Publish(PathOf(key), partial => File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(saved, AnalysisJson.Default.SavedAnalysis)));
                if (!File.Exists(PathOf(inputs)))
                    ResultCache.Publish(PathOf(inputs), partial => File.WriteAllText(partial, ""));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Без записи следующий запуск повторит анализаторы целиком.
            }
        });
    }

    private void Keep(string key, SavedAnalysis saved)
    {
        lock (_guard)
        {
            if (!_recent.ContainsKey(key))
                _order.Enqueue(key);
            _recent[key] = saved;
            if (_order.Count > Capacity)
                _recent.Remove(_order.Dequeue());
        }
    }

    private string PathOf(string key) => Path.Combine(directory, key[..2], key + ".json");

    private static string Digest(IEnumerable<string> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            hash.AppendData(BitConverter.GetBytes(part.Length));
            hash.AppendData(Encoding.UTF8.GetBytes(part));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
