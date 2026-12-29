using System.Text;

namespace Sfah.Worker;

/// <summary>
/// Всё, чем отличаются сборки одного и того же кода из двух мест: корень worktree, папка, куда пишет сравнение, хеш коммита,
/// который SDK вписывает в версию сборки, и пространство имён точки входа xunit, в котором стоит хеш пути. Во входах они заменяются метками, а в готовых файлах — значениями другого места.
/// </summary>
/// <param name="Output">Папка результатов вне worktree или пустая строка.</param>
/// <param name="Commit">Хеш коммита из версии сборки или пустая строка.</param>
/// <param name="EntryPoint">Пространство имён точки входа xunit или пустая строка.</param>
internal sealed record Places(string Root, string Output, string Commit, string EntryPoint = "")
{
    private const string RootMark = "{sfah-root}", OutputMark = "{sfah-output}", CommitMark = "{sfah-commit}", EntryPointMark = "{sfah-entry-point}";

    /// <summary>Пути этого места с их метками. Коммит сюда не входит: его длина всегда одна.</summary>
    public IEnumerable<string> Folders => new[] { Output, Root }.Where(folder => folder.Length > 0);

    public string ToPortable(string text)
    {
        // Порядок замен один и тот же в обоих местах, поэтому равные тексты с метками значат, что исходные тексты
        // отличаются только этими подстановками.
        if (Output.Length > 0)
            text = text.Replace(Output, OutputMark, StringComparison.Ordinal);
        text = text.Replace(Root, RootMark, StringComparison.Ordinal);
        if (EntryPoint.Length > 0)
            text = text.Replace(EntryPoint, EntryPointMark, StringComparison.Ordinal);
        return Commit.Length > 0 ? text.Replace(Commit, CommitMark, StringComparison.Ordinal) : text;
    }

    public string FromPortable(string text) => text
        .Replace(OutputMark, Output, StringComparison.Ordinal)
        .Replace(RootMark, Root, StringComparison.Ordinal)
        .Replace(EntryPointMark, EntryPoint, StringComparison.Ordinal)
        .Replace(CommitMark, Commit, StringComparison.Ordinal);

    /// <summary>Текст этого места, каким он был бы в другом.</summary>
    public string MoveTo(Places other, string text) => other.FromPortable(ToPortable(text));

    public bool IsMentionedIn(string text) =>
        Folders.Any(folder => text.Contains(folder, StringComparison.Ordinal)) || Commit.Length > 0 && text.Contains(Commit, StringComparison.Ordinal)
        || EntryPoint.Length > 0 && text.Contains(EntryPoint, StringComparison.Ordinal);
}

/// <summary>Результат нельзя перенести точно. Проект компилируется как обычно.</summary>
internal sealed class NotMovableException(string reason) : Exception(reason);
