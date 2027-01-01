using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Sfah.Worker.Engine;

/// <summary>Один результат сборки: содержимое лежит в хранилище или у внешнего источника копии.</summary>
/// <param name="Source">Файл вне worktree, с которого результат скопирован, или пусто.</param>
internal sealed record KeptFile(string Path, string Hash, int Mode, long Written, string Source);

/// <summary>
/// Содержимое результатов по хешу. Если исходники прежние, а результатов нет или на их месте результаты другой ветки, их возвращают
/// отсюда. Верность проверяет та же сверка, что и у сборки, в которой ничего не изменилось.
/// </summary>
internal sealed class Kept(ResultCache store)
{
    /// <summary>Дополняет хранилище результатами этой сборки. null: какой-то результат сохранить нельзя.</summary>
    public KeptFile[]? Keep(BuildRecord record)
    {
        var prefix = record.Root + Path.DirectorySeparatorChar;
        var origins = record.Copies.Where(pair => !pair.From.StartsWith(prefix, StringComparison.Ordinal)).ToLookup(pair => pair.To, pair => pair.From, StringComparer.Ordinal);
        var facts = record.Facts;
        string[] outputs = [.. facts.Paths.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && (facts.UseOf(path) & FileUse.Output) != 0)];
        // О файле, который видели только в списке папки, известно лишь имя.
        string[] seen = [.. GeneratedFiles.Among([.. facts.OnlyListed.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && GeneratedFiles.IsInOutputs(path, record.Root) && File.Exists(path))], record.Root)];
        var stored = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var originStates = new ConcurrentDictionary<string, FileState?>(StringComparer.Ordinal);
        var kept = new ConcurrentBag<KeptFile>();
        var isWhole = true;
        Parallel.ForEach(Partitioner.Create(outputs.Concat(seen).ToArray(), loadBalance: true), (path, state) =>
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.LinkTarget is not null)
                    throw new IOException(path);
                var hash = facts.HashOf(path) is { Length: > 0 } known ? known : Facts.Hash(path);
                var source = origins[path].FirstOrDefault(from => facts.StateOf(from) is { } then && originStates.GetOrAdd(from, FileState.Of) == then) ?? "";
                if (source.Length == 0 && stored.TryAdd(hash, true) && store.ObjectPath(hash) is var target && !File.Exists(target))
                    ResultCache.Publish(target, partial => CopyExactly(path, partial, hash));
                kept.Add(new KeptFile(path, hash, OperatingSystem.IsWindows() ? 0 : (int)info.UnixFileMode, info.LastWriteTimeUtc.Ticks, source));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref isWhole, false);
                state.Stop();
            }
        });
        return isWhole ? [.. kept.OrderBy(file => file.Path, StringComparer.Ordinal)] : null;
    }

    /// <summary>
    /// Возвращает результаты прежней сборки, если изменились только они.
    /// </summary>
    /// <param name="current">Запись того, что лежит на диске сейчас. Её лишние результаты удаляются, чужие файлы не трогаются.</param>
    /// <param name="differences">Чем диск отличается от записи.</param>
    /// <returns>Сколько файлов вернулось. null: изменилось что-то ещё или содержимого больше нет, и на диске ничего не тронуто.</returns>
    public int? Restore(BuildRecord record, BuildRecord? current, List<Difference> differences)
    {
        if (record.Kept is not { Length: > 0 } all)
            return null;
        var facts = record.Facts;
        var kept = all.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var prefix = record.Root + Path.DirectorySeparatorChar;
        var folders = kept.Keys.Select(path => Path.GetDirectoryName(path)!).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in folders.ToArray())
            for (var up = Path.GetDirectoryName(folder); up is not null && up.StartsWith(prefix, StringComparison.Ordinal) && folders.Add(up);)
                up = Path.GetDirectoryName(up);
        var restored = new List<KeptFile>();
        var extra = new List<string>();
        var isEmptied = false;
        foreach (var (path, kind) in differences)
        {
            if (kept.TryGetValue(path, out var file))
                restored.Add(file);
            // Папку создадут её файлы, а пустую — строки ниже.
            else if (kind == Change.Removed && (folders.Contains(path) || path.StartsWith(prefix, StringComparison.Ordinal) && GeneratedFiles.IsInOutputs(path, record.Root) && facts.Listed.Contains(path)))
                isEmptied = true;
            else if (kind == Change.Added && current is not null && current != record && (current.Facts.UseOf(path) & FileUse.Output) != 0)
                extra.Add(path);
            else
                return null;
        }
        if (restored.Count == 0 && extra.Count == 0 && !isEmptied && current is null)
            return null;
        // Сверка видит не всё: другой результат текущей сборки мог лежать там, куда прежняя не заглядывала.
        if (current is not null && current != record)
            extra.AddRange(current.Facts.Paths.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && (current.Facts.UseOf(path) & FileUse.Output) != 0 && !kept.ContainsKey(path) && File.Exists(path)));
        string[] removed = [.. extra.Distinct()];
        if (removed.Length > 0 && GeneratedFiles.Among(removed, record.Root).Count != removed.Length)
            return null;
        // Содержимое проверяется один раз на хеш, до первой записи в worktree.
        var sources = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var isLost = false;
        Parallel.ForEach(restored.GroupBy(file => file.Hash), (group, state) =>
        {
            var from = group.Select(file => file.Source).Where(source => source.Length > 0).Append(store.ObjectPath(group.Key)).FirstOrDefault(source => File.Exists(source) && Facts.Hash(source) == group.Key);
            if (from is not null)
            {
                sources[group.Key] = from;
                return;
            }
            Volatile.Write(ref isLost, true);
            state.Stop();
        });
        if (isLost)
            return null;

        foreach (var path in removed)
            File.Delete(path);
        foreach (var folder in restored.Select(file => Path.GetDirectoryName(file.Path)!).Concat(facts.Listed.Where(folder => folder.StartsWith(prefix, StringComparison.Ordinal) && GeneratedFiles.IsInOutputs(folder, record.Root))).Distinct())
            Directory.CreateDirectory(folder);
        Parallel.ForEach(Partitioner.Create(restored, loadBalance: true), file =>
        {
            File.Copy(sources[file.Hash], file.Path, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file.Path, (UnixFileMode)file.Mode);
            File.SetLastWriteTimeUtc(file.Path, new DateTime(file.Written, DateTimeKind.Utc));
            facts.Update(file.Path, file.Hash);
        });
        return restored.Count;
    }

    /// <summary>Где лежит содержимое с этим хешем. null: его нет или оно испорчено.</summary>
    public string? Find(string hash) => store.ObjectPath(hash) is var path && File.Exists(path) && Facts.Hash(path) == hash ? path : null;

    private static void CopyExactly(string from, string to, string hash)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        string actual;
        try
        {
            using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
            var total = 0;
            while (total < buffer.Length && input.Read(buffer, total, buffer.Length - total) is > 0 and var n)
                total += n;
            if (total < buffer.Length)
            {
                if (total > 0)
                    output.Write(buffer, 0, total);
                actual = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, total)));
            }
            else
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                output.Write(buffer, 0, total);
                hasher.AppendData(buffer, 0, total);
                while (input.Read(buffer, 0, buffer.Length) is > 0 and var read)
                {
                    output.Write(buffer, 0, read);
                    hasher.AppendData(buffer, 0, read);
                }
                Span<byte> digest = stackalloc byte[32];
                hasher.GetHashAndReset(digest);
                actual = Convert.ToHexStringLower(digest);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        if (actual == hash)
            return;
        File.Delete(to);
        throw new IOException($"{from} changed");
    }
}
