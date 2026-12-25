using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

/// <summary>
/// README случая пишется на английском, а консоль и case.json остаются на русском. Здесь перевод видов и описаний шагов.
/// </summary>
internal static partial class English
{
    private static readonly Dictionary<string, string> Kinds = new(StringComparer.Ordinal)
    {
        ["тело: оператор"] = "body: statement",
        ["тело: вызов другого проекта"] = "body: call into another project",
        ["тело: литерал"] = "body: literal",
        ["тело: оператор удалён"] = "body: statement removed",
        ["член: добавить"] = "member: add",
        ["член: удалить"] = "member: remove",
        ["поле для соседнего файла"] = "field for another file",
        ["член: переименовать везде"] = "member: rename everywhere",
        ["член: переименовать объявление"] = "member: rename the declaration",
        ["член по шаблону"] = "pattern member",
        ["член: другой тип"] = "member: another type",
        ["член: модификатор"] = "member: modifier",
        ["член: параметр"] = "member: parameter",
        ["только для зависимых"] = "breaks dependents only",
        ["перегрузка"] = "overload",
        ["константа"] = "constant",
        ["перечисление"] = "enum",
        ["базовый тип"] = "base type",
        ["интерфейс: новый член"] = "interface: new member",
        ["атрибут"] = "attribute",
        ["nullable"] = "nullable",
        ["using"] = "using",
        ["partial"] = "partial",
        ["метод расширения"] = "extension method",
        ["оператор типа"] = "type operator",
        ["запись"] = "record",
        ["обобщение"] = "generic",
        ["пустые строки и комментарии"] = "blank lines and comments",
        ["директива"] = "directive",
        ["синтаксис сломан"] = "broken syntax",
        ["файл: добавить"] = "file: add",
        ["файл: удалить"] = "file: delete",
        ["файл: переместить"] = "file: move",
        ["файл: взять из соседнего worktree"] = "file: take from another worktree",
        ["проект"] = "project",
        ["начало"] = "start",
        ["починка"] = "repair",
        ["откат"] = "undo",
        ["ветка"] = "branch",
        ["без изменений"] = "no change",
        ["сборка"] = "build",
        ["состояние"] = "state",
        ["прежнее состояние"] = "earlier state",
        ["соседний worktree"] = "another worktree",
        ["ложный зелёный"] = "false green",
        ["ложный красный"] = "false red",
        ["другие диагностики"] = "different diagnostics",
        ["другой код завершения"] = "different exit code",
        ["ссылочная сборка разошлась"] = "different reference assembly",
        ["не проверено"] = "not checked",
        ["проверено вопреки эталону"] = "checked although the reference check was not",
        [Outcome.Unconfirmed] = "cache not confirmed",
        [Difference.FullCheck] = "sfah check --no-cache",
        [Difference.Stock] = "stock csc",
        [Difference.Worker] = "the full check inside the worker",
    };

    // Имена и куски кода в описаниях остаются как есть, поэтому заменяются только целые обороты. Длинные стоят раньше коротких.
    private static readonly (Regex From, string To)[] Phrases =
    [
        .. new[]
        {
            ("только в объявлении", "only in the declaration"), ("только в своём проекте", "only in its own project"),
            ("везде, кроме ", "everywhere except "), ("везде$", "everywhere"),
            ("параметр added", "parameter added"), ("параметры в обратном порядке", "parameters in reverse order"), ("параметров (?=[0-9])", "parameters "),
            ("лишний параметр типа", "extra type parameter"), ("(?<=: )параметр ", "parameter "),
            ("с другим nullable", "with different nullability"),
            ("без базовых типов", "without base types"), ("без базового типа", "without the base type"), ("другой базовый тип", "another base type"),
            ("без вариантности", "without variance"), ("больше не record", "no longer a record"), ("(?<=: )без ", "without "),
            ("концы строк ", "line endings "), ("(?<=: )вставлено ", "inserted "), (" вокруг ", " around "),
            ("удалён токен ", "removed token "), ("мусор перед ", "garbage before "), (", позиция (?=[0-9]+$)", ", position "),
            ("(?<=: )копия ", "copy of "), ("взят из соседнего worktree", "taken from another worktree"), ("удалён$", "deleted"), ("новый файл$", "new file"), ("(?<=: )удалён ", "removed "),
            ("^возврат на ([0-9]+) шагов$", "back by $1 steps"), ("^отменён последний шаг$", "last step undone"), ("^на ([0-9]+) шагов назад$", "$1 steps back"),
            ("^шагов ([0-9]+)$", "$1 steps"), ("^переход на ", "switched to "), ("^повторная проверка$", "checked again"),
            ("^первая проверка$", "first check"), ("^полная проверка$", "full check"),
        }.Select(pair => (new Regex(pair.Item1, RegexOptions.CultureInvariant), pair.Item2)),
    ];

    /// <summary>Вид шага или расхождения и то, с чем сравнивали. Незнакомый вид остаётся как есть, для правок его ловит selftest.</summary>
    public static string Kind(string kind) => Kinds.GetValueOrDefault(kind, kind);

    public static string Note(string note) => Phrases.Aggregate(note, (text, phrase) => phrase.From.Replace(text, phrase.To));

    /// <summary>Сами диагностики не переводятся: это вывод программ.</summary>
    public static string Line(string line) =>
        line.StartsWith(Outcome.InReference, StringComparison.Ordinal) ? "reference assembly: " + line[Outcome.InReference.Length..] : line;

    /// <summary>Русские слова, которых нет в самом коде: их забыли перевести.</summary>
    public static IEnumerable<string> Untranslated(string text, IEnumerable<string> sources) =>
        Russian().Matches(text).Select(m => m.Value).Where(word => !sources.Any(source => source.Contains(word, StringComparison.Ordinal)));

    [GeneratedRegex("[А-Яа-яЁё]+")]
    private static partial Regex Russian();
}
