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
            if (!expression.Contains('(') || !PathLike().IsMatch(expression))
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
