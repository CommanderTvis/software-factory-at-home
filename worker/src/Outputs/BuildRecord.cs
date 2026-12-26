using System.Text.Json.Serialization;

namespace Sfah.Worker;

/// <summary>Откуда взялся файл в папке сборки, если его не записал компилятор и не скопировала задача Copy.</summary>
internal enum SideKind
{
    /// <summary>Текст с метками вместо корня и коммита.</summary>
    Text,

    /// <summary>Байты, одинаковые во всех worktree.</summary>
    Binary,

    /// <summary>Хеш списка строк, как его считает задача Hash.</summary>
    Hash,

    /// <summary>Рабочий файл MSBuild, без которого он обойдётся: в новом worktree его не создают, а в старом не трогают.</summary>
    Disposable,
}

/// <param name="Content">Имя объекта в хранилище. У <see cref="SideKind.Hash"/> — объект со списком строк.</param>
/// <param name="Tail">Что стоит в файле после хеша.</param>
/// <param name="IgnoresCase">Задача Hash привела строки к одному регистру.</param>
/// <param name="Owner">Компиляция проекта, в чьей папке лежит файл.</param>
/// <param name="Sources">
/// Компиляции, результат которых MSBuild считает входами этого файла, хотя содержимое от них не зависит. Файл не должен быть старше.
/// </param>
/// <param name="Mode">Права файла в Unix: программу, которая запускает сборку, SDK делает исполняемой.</param>
internal sealed record SideFile(string Path, SideKind Kind, string Content, string Tail = "", bool IgnoresCase = false, int Owner = -1, int[]? Sources = null, int Mode = 0);

internal sealed record CopiedFile(string Source, string Target);

/// <summary>Одна компиляция с тем, что MSBuild сделал с её результатом.</summary>
internal sealed record RecordedProject
{
    public required string Project { get; init; }
    public required string Framework { get; init; }
    public required string Cwd { get; init; }

    /// <summary>Аргументы, с которыми компилятор вызвала сборка, в её порядке.</summary>
    public required string[] Args { get; init; }

    /// <summary>Сборка, PDB, ссылочная сборка и документация.</summary>
    public required string[] Outputs { get; init; }

    public required string[] Hashes { get; init; }

    /// <summary>Копии в порядке, в котором их делал MSBuild.</summary>
    public required CopiedFile[] Copies { get; init; }

    /// <summary>Имя сборки и всё, на что она ссылается: от этого зависят deps.json и состав копий.</summary>
    public required string Identity { get; init; }

    /// <summary>В PDB вложены файлы, о которых не знает git, и новый исходник меняет аргументы.</summary>
    public bool EmbedsUntracked { get; init; }

    /// <summary>Цель, которая переписала сборку после компилятора. Собрать такой проект может только MSBuild, а готовым он годится, пока ничего под ним не менялось.</summary>
    public string? FinishedBy { get; init; }
}

/// <summary>Сборка-спутник с переводами. Её атрибуты SDK берёт у главной сборки, а в них бывает и коммит.</summary>
/// <param name="Follows">Компиляция главной сборки.</param>
internal sealed record Satellite(int Follows, string Cwd, string[] Args, string[] Outputs, string[] Hashes);

/// <summary>Свойства проекта, по которым <c>dotnet test</c> выбирает, чем и как запустить тесты.</summary>
internal sealed record TestProject(string Project, string Framework, Dictionary<string, string> Values);

/// <summary>
/// Запись одной сборки: из неё известно происхождение каждого файла в папках сборки. Пути внутри worktree записаны через метку корня,
/// поэтому запись подходит любому worktree с теми же проектными файлами.
/// </summary>
internal sealed record BuildRecord
{
    public const string CurrentFormat = "8";

    public string Format { get; init; } = CurrentFormat;
    public required string Root { get; init; }
    public required string Commit { get; init; }

    /// <summary>Компиляции, зависимости раньше зависимых.</summary>
    public required RecordedProject[] Projects { get; init; }

    public required Satellite[] Satellites { get; init; }

    public required PlannedProject[] Plans { get; init; }
    public required ProjectInputs[] Inputs { get; init; }

    /// <summary>Объект со списком файлов worktree.</summary>
    public required string Files { get; init; }

    /// <summary>
    /// Копии, которые сборка положила среди исходников и которых до неё не было. Они её продукт, а не исходник: удалённые или ещё не сделанные
    /// в новом worktree, они появятся вместе с остальными копиями.
    /// </summary>
    public string[] Placed { get; init; } = [];

    /// <summary>Хеш файлов, которые мог прочитать шаг после компилятора. Пусто, если таких шагов нет.</summary>
    public string Around { get; init; } = "";

    public required SideFile[] Sides { get; init; }

    /// <summary>Копии, которые не принадлежат ни одной компиляции.</summary>
    public required CopiedFile[] Copies { get; init; }

    /// <summary>Файлы, которые прочитал не компилятор и не Copy: файл, хеш и задача.</summary>
    public required Dictionary<string, Reading> Watched { get; init; }

    /// <summary>Хеши значений переменных окружения, которые прочитали проектные файлы.</summary>
    public required Dictionary<string, string> Variables { get; init; }

    /// <summary>Файл, в котором коммит записан так, что заменить его нельзя.</summary>
    public string? Committed { get; init; }

    /// <summary>Чужая задача, результат которой может зависеть от коммита.</summary>
    public string? Foreign { get; init; }

    /// <summary>Почему запись годится только тому worktree, где сделана.</summary>
    public string? Local { get; init; }

    public required TestProject[] Tests { get; init; }
}

internal sealed record Reading(string Hash, string By);

/// <summary>Что лежит в папках сборки одного worktree после последнего ответа.</summary>
/// <param name="Keys">Ключи входов каждой компиляции, после проектов идут спутники.</param>
/// <param name="Hashes">Хеши её выходов.</param>
/// <param name="Outputs">Вывод компилятора: предупреждения показываются и тогда, когда проект не менялся.</param>
internal sealed record BuildState(string Record, string[] Keys, string[][] Hashes, string[] Outputs);

/// <summary>Ответ на <c>prepare</c> и <c>record</c>.</summary>
internal sealed record BuildAnswer
{
    /// <summary><c>ready</c>, <c>errors</c>, <c>refused</c> или <c>again</c>: сборку нужно повторить, чтобы записать её целиком.</summary>
    public required string Status { get; init; }

    public string Reason { get; init; } = "";
    public string Output { get; init; } = "";
    public TestProject[] Tests { get; init; } = [];
    public string[] Compiled { get; init; } = [];
    public int Projects { get; init; }
    public int Copied { get; init; }
    public Dictionary<string, double> Stages { get; init; } = [];

    public static BuildAnswer Refuse(string reason) => new() { Status = "refused", Reason = reason };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(BuildRecord))]
[JsonSerializable(typeof(BuildState))]
[JsonSerializable(typeof(BuildAnswer))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class RecordJson : JsonSerializerContext;

/// <summary>Обычная сборка нужна: быстрый путь её точно не повторит. Причину видит пользователь, поэтому она по-английски.</summary>
internal sealed class RefusedException(string reason) : Exception(reason);
