using System.Text.Json.Serialization;

namespace Sfah.Publish;

/// <param name="Compiler">Папка компилятора в SDK.</param>
/// <param name="Root">Рабочая копия. В ответе вместо неё стоит <see cref="Mark"/>: в соседней копии он обязан быть тем же.</param>
internal sealed record FrontTask(string Compiler, string Root, Mode Mode, List<Project> Projects)
{
    public const string Mark = "{root}";
}

[JsonConverter(typeof(JsonStringEnumConverter<Mode>))]
internal enum Mode
{
    /// <summary>Сразу после настоящей сборки: всё сверяется с ней и запоминается.</summary>
    First,
    /// <summary>Что дадут генераторы не из SDK.</summary>
    Generators,
    /// <summary>Что скажут анализаторы не из SDK, если генераторы дали прежнее.</summary>
    Analyzers,
}

/// <param name="Directory">Папка проекта: от неё считаются пути в команде.</param>
/// <param name="Arguments">Команда компилятора без имени программы.</param>
/// <param name="Outside">Генераторы и анализаторы не из SDK, путями из команды.</param>
/// <param name="Files">Файлы, которых может не быть на месте: путь и где лежит содержимое.</param>
/// <param name="Symbols">Отладочный файл настоящей сборки или сборка, внутри которой он лежит. Нужен первому запуску.</param>
/// <param name="Generated">Что создали генераторы при первом запуске.</param>
internal sealed record Project(string Directory, string Arguments, HashSet<string> Outside, Dictionary<string, string> Files, string? Symbols, List<Generated>? Generated);

internal sealed record Generated(string Path, string Text);

/// <param name="Refusal">Почему ответу нельзя верить.</param>
/// <param name="Produced">Созданное генераторами не из SDK и их сообщения: имя и хеш.</param>
/// <param name="Said">Хеш сообщений анализаторов.</param>
/// <param name="Generated">Всё созданное, только при первом запуске.</param>
internal sealed record Outcome(string? Refusal, SortedDictionary<string, string> Produced, string? Said, List<Generated>? Generated);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(FrontTask))]
[JsonSerializable(typeof(List<Outcome>))]
internal sealed partial class Json : JsonSerializerContext;
