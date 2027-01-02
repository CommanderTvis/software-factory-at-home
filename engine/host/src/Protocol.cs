using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Sfah.Engine;

/// <summary>Что сделать. Этот файл включён и в воркер.</summary>
internal sealed record HostOrder
{
    /// <summary><c>build</c> или <c>evaluate</c>.</summary>
    public required string Op { get; init; }

    /// <summary>Файл, куда записать ответ.</summary>
    public required string Answer { get; init; }

    /// <summary>Проект или решение для <c>build</c>, проекты для <c>evaluate</c>.</summary>
    public string[] Projects { get; init; } = [];

    public Dictionary<string, string> Properties { get; init; } = [];

    public bool Restore { get; init; }

    /// <summary>Папка, из которой вызвали сборку: проекты видят её как MSBuildStartupDirectory. Пусто: папка проекта.</summary>
    public string Cwd { get; init; } = "";

    /// <summary>Подробность вывода dotnet build, <c>minimal</c> или <c>quiet</c>. Пусто: такой вывод не нужен.</summary>
    public string Verbosity { get; init; } = "";

    /// <summary>Закончить вывод итогом, как dotnet build. dotnet test его не печатает.</summary>
    public bool Summary { get; init; }

    public int Cores { get; init; } = 1;

    /// <summary>Папка для записей слежки: сюда пишут этот процесс и те, кого запустят задачи.</summary>
    public string Trace { get; init; } = "";

    /// <summary>Подмена csc: папка и имя. Пусто: компилирует сам SDK.</summary>
    public string Compiler { get; init; } = "";

    /// <summary>Вызывать компилятор, даже если его результат выглядит свежим: команды нужны, а верить чужому результату нельзя.</summary>
    public bool CompileAll { get; init; }

    /// <summary>Корень worktree: о файлах вне его задачи не отчитываются.</summary>
    public string Root { get; init; } = "";

    /// <summary>Свойства и типы элементов для <c>evaluate</c>. Пусто: все.</summary>
    public string[] PropertyNames { get; init; } = [];

    public string[] ItemTypes { get; init; } = [];

    /// <summary>Цели, которые нужно выполнить до чтения элементов.</summary>
    public string[] Targets { get; init; } = [];
}

internal sealed record HostAnswer
{
    /// <summary>Сбой самого движка: про проект ничего не известно.</summary>
    public string? Error { get; init; }

    /// <summary>Чего не хватило движку в машинном коде. Ответа нет, и процесс уже завершается: сборку повторит движок на среде выполнения.</summary>
    public string? Missed { get; init; }

    /// <summary>Чужие сборки, задачи которых движок в машинном коде отдал процессу со средой выполнения.</summary>
    public string[] Foreign { get; init; } = [];

    public bool IsSuccess { get; init; }

    /// <summary>Сколько секунд шло восстановление пакетов и сколько все цели вместе с ним.</summary>
    public double RestoreSeconds { get; init; }

    public double Seconds { get; init; }

    /// <summary>Ошибки и предупреждения строками, как их печатает MSBuild.</summary>
    public string[] Messages { get; init; } = [];

    /// <summary>Те из них, которые стоковая сборка повторяет и тогда, когда компилировать нечего.</summary>
    public string[] Lasting { get; init; } = [];

    /// <summary>Вывод целиком, как его напечатала бы команда dotnet: его пишет логгер самого MSBuild.</summary>
    public string Console { get; init; } = "";

    /// <summary>Строки этого вывода, которые стоковая сборка печатает и тогда, когда делать нечего: сообщения целей и предупреждения не от компилятора.</summary>
    public HostLine[] Said { get; init; } = [];

    public HostCompilation[] Compilations { get; init; } = [];

    /// <summary>Входы компиляций, которые MSBuild пропустил как свежие.</summary>
    public string[] CompileInputs { get; init; } = [];

    /// <summary>Копии, о которых просили задачи Copy: откуда и куда.</summary>
    public string[][] Copies { get; init; } = [];

    /// <summary>Ссылочные сборки, которые копируются, только если изменились.</summary>
    public string[][] ReferenceCopies { get; init; } = [];

    /// <summary>Файлы, которым нужно больше, чем их имя: путь и кто может читать содержимое, задача или <c>@цель</c>. <c>=задача</c> читает только открытые члены сборки, <c>~задача</c> только её имя и версии, <c>+задача</c> переписывает файл, см. <see cref="Steps"/>.</summary>
    public Dictionary<string, string> Readers { get; init; } = [];

    /// <summary>
    /// Содержимое файлов могло читать то, о чём задачи не говорят: незнакомая задача внутри процесса, функция свойства
    /// или цель с входами, которые нельзя перечислить. Тогда всякое чтение этим процессом значит зависимость.
    /// </summary>
    public string[] Uncertain { get; init; } = [];

    /// <summary>Проект вправе записать куда-нибудь имя ветки. Иначе важен только коммит.</summary>
    public bool KnowsBranch { get; init; }

    /// <summary>
    /// Незнакомые задачи, которые MSBuild выполняет в отдельном процессе: имя и сборка. Прочитанное ими видно по слежке за этим процессом,
    /// если сборку действительно открывал он.
    /// </summary>
    public string[][] Isolated { get; init; } = [];

    /// <summary>Значения, в которых путь или коммит спрятан хешем, а как он посчитан, известно.</summary>
    public HostHash[] Hashes { get; init; } = [];

    /// <summary>Кто ещё мог записать хеш пути: в другом worktree его результаты могут быть другими, и по их тексту этого не видно.</summary>
    public string[] Hiding { get; init; } = [];

    /// <summary>Незнакомые задачи, которые умеют спрашивать git.</summary>
    public string[] GitReaders { get; init; } = [];

    /// <summary>Незнакомые цели, которые MSBuild пропустил как свежие: что они писали, эта сборка не видела.</summary>
    public string[] Skipped { get; init; } = [];

    /// <summary>
    /// Объявленные результаты незнакомых целей, которые что-то копируют. Свежую цель MSBuild пропускает, а объявить она могла не всё: только файл-отметку.
    /// </summary>
    public string[] Markers { get; init; } = [];

    /// <summary>Задачи, которые дорабатывают сборку после компиляции и которые движок умеет повторить сам.</summary>
    public HostStep[] Steps { get; init; } = [];

    /// <summary>Команды задач Exec и задачи, которые запускают тесты.</summary>
    public HostCommand[] Commands { get; init; } = [];

    /// <summary>Все файлы проектов, прочитанные этой сборкой, и сборки чужих задач: в них ищут имена переменных окружения.</summary>
    public string[] Imported { get; init; } = [];

    public string[] TaskAssemblies { get; init; } = [];

    /// <summary>Файлы проектов этого worktree: их правка меняет саму сборку.</summary>
    public string[] Imports { get; init; } = [];

    public HostOutput[] Outputs { get; init; } = [];
    public HostScope[] Scopes { get; init; } = [];
    public HostEvaluation[] Evaluations { get; init; } = [];
}

/// <param name="Text">Текст команды или имя задачи с тестами.</param>
/// <param name="IsTest">Задача, которая запускает тесты. Что запускает команда, видно только по слежке.</param>
/// <param name="IsRepeated">Стоковая сборка выполняет её каждый раз, даже когда ничего не изменилось. Иначе цель с нею свежая, пока на месте <paramref name="Outputs"/>.</param>
/// <param name="Project">Корневой проект решения, который запустил эту команду, или пусто.</param>
/// <param name="IgnoresExitCode">У задачи Exec включён IgnoreExitCode: код возврата мог быть ненулевым.</param>
internal sealed partial record HostCommand(string Text, bool IsTest, bool IsRepeated, string[] Outputs, string Project = "", bool IgnoresExitCode = false)
{
    /// <summary>Задачи, которые запускают тесты прямо во время сборки: VSTest и Microsoft.Testing.Platform из SDK и пакетов, xUnit и NUnit из своих.</summary>
    public static bool RunsTests(string task) => task[(task.LastIndexOf('.') + 1)..] is "VSTestTask" or "VSTestTask2" or "InvokeTestingPlatformTask" or "xunit" or "xunit2" or "NUnit" or "NUnit3" or "MSTest";

    [GeneratedRegex(@"^\s*(""?[\w./~-]+""?\s+(--version|-version|version|-v|-V)|(echo|chmod|mkdir|exit)\b[^;|&`$<>\n]*)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Constant();

    /// <summary>
    /// Ничего не проверяет, хотя файлов и не пишет: печатает свой же текст, меняет права или спрашивает версию программы, чья смена видна по ней самой.
    /// </summary>
    public static bool ChecksNothing(string command) => Constant().IsMatch(command);
}

/// <param name="IsWarning">Предупреждение, иначе обычное сообщение: его не печатает <c>-v quiet</c>.</param>
internal sealed record HostLine(string Text, bool IsWarning);

/// <summary>Команда csc одного проекта.</summary>
internal sealed record HostCompilation(string Project, string Directory, string Command);

/// <param name="Target">Сборка, которую задача переписывает.</param>
/// <param name="Parameters">Имя параметра и его значения. Пути полные.</param>
internal sealed record HostStep(string Project, string Task, string Assembly, string Target, string[][] Parameters)
{
    /// <summary>Пометка читателя: файл переписывает такая задача.</summary>
    public const string Mark = "+";

    /// <summary>Параметр со ссылками проекта. Из них такая задача узнаёт только типы.</summary>
    public const string References = "ReferencePaths";
}

/// <param name="Kind">Кто считал.</param>
/// <param name="Items">Слагаемые.</param>
internal sealed record HostHash(string Kind, bool IgnoresCase, string[] Items, string Value)
{
    /// <summary>Задача Hash.</summary>
    public const string Task = "Hash";

    /// <summary>Папка для исходников из пакета, в которые SDK подставил значения проекта: хеш этих значений, а среди них и путь.</summary>
    public const string Content = "content";

    /// <summary>Пространство имён точки входа xUnit v3: хеш пути проекта.</summary>
    public const string Xunit = "xUnit";
}

internal sealed record HostOutput(string Project, string Framework, string Directory, string Assembly);

/// <summary>Границы одного проекта решения: его файлы, ссылки и папки результатов.</summary>
internal sealed record HostScope(string Project, string[] Imports, string[] References, string[] Outputs, string[] TouchedFiles, string[] TouchedFolders);

internal sealed record HostEvaluation
{
    public required string Project { get; init; }

    /// <summary>Глобальные свойства этого вычисления, у внутренних сборок среди них TargetFramework.</summary>
    public required Dictionary<string, string> Globals { get; init; }

    public required Dictionary<string, string> Properties { get; init; }
    public required Dictionary<string, HostItem[]> Items { get; init; }
    public string[] Imports { get; init; } = [];
}

internal sealed record HostItem(string Include, Dictionary<string, string> Metadata);

[JsonSerializable(typeof(HostOrder))]
[JsonSerializable(typeof(HostAnswer))]
internal sealed partial class HostJson : JsonSerializerContext;

/// <summary>
/// Нарочные ошибки движка: проверка engine/proof.cs включает их по одной и обязана каждую найти. Без переменной окружения их нет.
/// </summary>
internal static class Fault
{
    private static readonly string? s_name = Environment.GetEnvironmentVariable("SFAH_ENGINE_FAULT");

    /// <summary>Подключённый файл не попал в запись.</summary>
    public static bool MissedImport => s_name == "import";

    /// <summary>Условие вычислено наоборот.</summary>
    public static bool WrongCondition => s_name == "condition";

    /// <summary>Одна из копий осталась прежней.</summary>
    public static bool StaleCopy => s_name == "copy";

    /// <summary>Цели самого репозитория пропущены.</summary>
    public static bool IgnoredTarget => s_name == "target";

    /// <summary>Зависимый проект не скомпилирован после смены открытых членов.</summary>
    public static bool StaleReference => s_name == "reference";

    /// <summary>То же у сборки без ссылочной: копию в bin зависимый проект получил слишком поздно.</summary>
    public static bool LateCopy => s_name == "late";

    /// <summary>Удалённый командой файл не попал в запись отсутствующих.</summary>
    public static bool MissedDeletion => s_name == "clean-reappear";

    /// <summary>Перечисленные командой папки не попали в запись.</summary>
    public static bool MissedListing => s_name == "clean-list";

    /// <summary>Файл самой программы из задачи не попал в запись.</summary>
    public static bool MissedProgram => s_name == "clean-program";

    /// <summary>Обращение команды к часам проигнорировано.</summary>
    public static bool IgnoredToolClock => s_name == "clean-clock";
}
