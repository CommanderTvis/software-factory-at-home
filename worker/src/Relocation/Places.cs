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
    /// <summary>С этого начинается каждая метка.</summary>
    private const string Mark = "{sfah-";
    private const string RootMark = "{sfah-root}", OutputMark = "{sfah-output}", CommitMark = "{sfah-commit}", EntryPointMark = "{sfah-entry-point}";

    /// <summary>Пути этого места с их метками. Коммит сюда не входит: его длина всегда одна.</summary>
    public IEnumerable<string> Folders => new[] { Output, Root }.Where(folder => folder.Length > 0);

    /// <summary>Стоит ли в тексте то, что похоже на метку. Такой текст нельзя отличить от текста, где на этом месте стоял путь.</summary>
    public static bool HasMark(string text) => text.Contains(Mark, StringComparison.Ordinal);

    /// <summary>Текст с метками. Равные тексты двух мест значат, что <see cref="MoveTo"/> делает из одного исходного текста другой: доказано в verified/reuse.</summary>
    /// <exception cref="NotMovableException">Метку написал автор.</exception>
    public string ToPortable(string text)
    {
        if (HasMark(text))
            throw new NotMovableException("в тексте стоит метка места");
        return AddMarks(text);
    }

    /// <summary>Замены без проверки: для текста, в котором метки уже поставил <see cref="ToPortable"/>.</summary>
    public string AddMarks(string text)
    {
        if (Output.Length > 0)
            text = text.Replace(Output, OutputMark, StringComparison.Ordinal);
        text = text.Replace(Root, RootMark, StringComparison.Ordinal);
        if (EntryPoint.Length > 0)
            text = text.Replace(EntryPoint, EntryPointMark, StringComparison.Ordinal);
        return Commit.Length > 0 ? text.Replace(Commit, CommitMark, StringComparison.Ordinal) : text;
    }

    /// <summary>Те же замены обратно и в обратном порядке.</summary>
    public string FromPortable(string text) => text
        .Replace(CommitMark, Commit, StringComparison.Ordinal)
        .Replace(EntryPointMark, EntryPoint, StringComparison.Ordinal)
        .Replace(RootMark, Root, StringComparison.Ordinal)
        .Replace(OutputMark, Output, StringComparison.Ordinal);

    /// <summary>Текст этого места, каким он был бы в другом.</summary>
    public string MoveTo(Places other, string text) => other.FromPortable(ToPortable(text));

    public bool IsMentionedIn(string text) =>
        Folders.Any(folder => text.Contains(folder, StringComparison.Ordinal)) || Commit.Length > 0 && text.Contains(Commit, StringComparison.Ordinal)
        || EntryPoint.Length > 0 && text.Contains(EntryPoint, StringComparison.Ordinal);
}

/// <summary>Результат нельзя перенести точно. Проект компилируется как обычно.</summary>
internal sealed class NotMovableException(string reason) : Exception(reason);
