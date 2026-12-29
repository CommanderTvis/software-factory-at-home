using System.Text.RegularExpressions;

namespace Sfah.Worker.Engine;

/// <summary>
/// Условия проектов, которые смотрят на часть пути: <c>$(MSBuildProjectDirectory.Contains('/tests/'))</c>. Весь путь worktree в файле виден и
/// так, а здесь решает кусок. Если он есть в пути одного worktree и его нет в пути другого, проект в них настроен по-разному.
/// </summary>
internal static partial class PathTests
{
    /// <summary>Имена свойств с путями. У имени проекта или версии такая же проверка от места не зависит.</summary>
    [GeneratedRegex("Dir|Path|Root|Folder", RegexOptions.IgnoreCase)]
    private static partial Regex PathLike();

    /// <summary>Чем спрашивают о части строки. Склейка пути, например NormalizePath, ни о чём не спрашивает.</summary>
    [GeneratedRegex("Contains|StartsWith|EndsWith|IndexOf|Equals|Compare|Replace|Split|Trim|Match", RegexOptions.IgnoreCase)]
    private static partial Regex Questions();

    [GeneratedRegex("'([^']*)'|\"([^\"]*)\"|`([^`]*)`|&quot;(.*?)&quot;|&apos;(.*?)&apos;|[(,]\\s*([^'\"`&$(),\\s][^'\"`&$(),]*?)\\s*(?=[,)])")]
    private static partial Regex Literals();

    /// <returns>Кусок, по которому эти два места отличаются, или null.</returns>
    public static string? Find(string text, string from, string to)
    {
        if (!text.Contains("$(", StringComparison.Ordinal))
            return null;
        (from, to) = (from + "/", to + "/");
        for (var at = 0; (at = text.IndexOf("$(", at, StringComparison.Ordinal)) >= 0;)
        {
            var end = End(text, at + 2);
            var expression = text[(at + 2)..end];
            at = end;
            if (!Questions().IsMatch(expression) || !PathLike().IsMatch(expression))
                continue;
            foreach (Match match in Literals().Matches(expression))
            {
                var literal = match.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value.Replace('\\', '/');
                // Из шаблона годятся только куски без особых знаков.
                foreach (var piece in expression.Contains("Regex", StringComparison.Ordinal) ? literal.Split([.. "/^$.|?*+()[]{}"]) : [literal])
                    if (piece.Any(char.IsLetterOrDigit) && from.Contains(piece, StringComparison.OrdinalIgnoreCase) != to.Contains(piece, StringComparison.OrdinalIgnoreCase))
                        return piece;
            }
        }
        return null;
    }

    /// <summary>Путь, который поднимается по папкам. Перед ним может стоять свойство с папкой: своей или корня.</summary>
    [GeneratedRegex(@"(?<![.\w])(?:[^\s""'`<>;,=()$*]*[/\\])?\.\.[/\\][^""'`<>;,|?\r\n]*")]
    private static partial Regex Climbing();

    /// <summary>
    /// Называет ли файл проекта то, что лежит рядом с репозиторием: <c>../../common/common.props</c>. У worktree в разных папках рядом разное.
    /// </summary>
    /// <param name="folder">Папка этого файла от корня worktree.</param>
    /// <returns>Файл или папка, которые есть рядом хотя бы с одним из двух мест, причём не одни и те же, или null.</returns>
    public static string? FindBeside(string text, string folder, string from, string to)
    {
        foreach (Match match in Climbing().Matches(text))
        {
            // Дальше свойства или шаблона имя неизвестно: тогда важна папка до него.
            var named = match.Value.Replace('\\', '/').Trim();
            if (named.IndexOfAny(['$', '*', '%', '@', ')']) is >= 0 and var unknown)
                named = named[..(named.LastIndexOf('/', unknown) + 1)];
            if (named.Length == 0 || named.StartsWith('/') && match.Index > 0 && text[match.Index - 1] is not (')' or '/'))
                continue;
            named = named.TrimStart('/');
            foreach (var start in new[] { folder, "" }.Distinct())
            {
                var (theirs, ours) = (Path.GetFullPath(Path.Combine(from, start, named)), Path.GetFullPath(Path.Combine(to, start, named)));
                var isInside = (theirs + "/").StartsWith(from + "/", StringComparison.Ordinal) && (ours + "/").StartsWith(to + "/", StringComparison.Ordinal);
                if (!isInside && theirs != ours && !IsAbove(theirs, from) && (Path.Exists(theirs) || Path.Exists(ours)))
                    return Path.Exists(ours) ? ours : theirs;
            }
        }
        return null;
    }

    /// <summary>Папка над самим worktree есть у всех, и её имя ничего не решает.</summary>
    private static bool IsAbove(string path, string root) => (root + "/").StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>Где кончается выражение: у закрывающей скобки или в конце текста.</summary>
    private static int End(string text, int at)
    {
        for (var depth = 1; at < text.Length; at++)
        {
            if (text[at] == '(')
                depth++;
            else if (text[at] == ')' && --depth == 0)
                return at;
        }
        return at;
    }
}
