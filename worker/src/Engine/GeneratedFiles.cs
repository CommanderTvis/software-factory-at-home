using System.Diagnostics;

namespace Sfah.Worker.Engine;

/// <summary>
/// Отличает результаты сборки от файлов пользователя. Удалять движок вправе только первые: те, что репозиторий велит git не замечать,
/// а вне git — лежащие в bin и obj.
/// </summary>
internal static class GeneratedFiles
{
    public static List<string> Among(IReadOnlyCollection<string> paths, string root)
    {
        if (paths.Count == 0)
            return [];
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "check-ignore", "-z", "--stdin" })
            start.ArgumentList.Add(argument);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        try
        {
            using var git = Process.Start(start)!;
            var answer = git.StandardOutput.ReadToEndAsync();
            _ = git.StandardError.ReadToEndAsync();
            using (var input = new StreamWriter(git.StandardInput.BaseStream))
                foreach (var path in paths)
                    input.Write(path + "\0");
            var ignored = answer.Result.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            git.WaitForExit();
            // 0 и 1: ответ есть, 128: это не репозиторий.
            if (git.ExitCode is 0 or 1)
                return [.. paths.Where(ignored.Contains)];
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            // Без git остаётся правило о папках.
        }
        return [.. paths.Where(path => IsInOutputs(path, root))];
    }

    public static bool IsInOutputs(string path, string root)
    {
        var sep = Path.DirectorySeparatorChar;
        var trim = root.Length > 1 && root[^1] == sep ? root.Length - 1 : root.Length;
        var rel = path.StartsWith(root.AsSpan(0, trim), StringComparison.Ordinal) && path.Length > trim && path[trim] == sep
            ? path.AsSpan(trim + 1)
            : Path.GetRelativePath(root, path).AsSpan();
        while (!rel.IsEmpty)
        {
            var next = rel.IndexOf(sep);
            var part = next < 0 ? rel : rel[..next];
            if (part.SequenceEqual("bin") || part.SequenceEqual("obj"))
                return true;
            if (next < 0)
                break;
            rel = rel[(next + 1)..];
        }
        return false;
    }
}
