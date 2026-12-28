namespace Sfah.Worker.Engine;

/// <summary>Что собрать: один проект со всеми, от кого он зависит, или решение.</summary>
/// <param name="Target">Полный путь к .csproj, .sln, .slnx или .slnf.</param>
/// <param name="Root">Корень worktree.</param>
/// <param name="Properties">Глобальные свойства сверх конфигурации, как <c>-p:имя=значение</c> у <c>dotnet build</c>.</param>
internal sealed record BuildOrder(string Target, string Root, string Configuration, IReadOnlyDictionary<string, string> Properties)
{
    /// <summary>Окружение того, кто просит собрать: проекты и программы из задач видят его. Не задано: окружение воркера.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Восстановить пакеты, как это делает <c>dotnet build</c>. false соответствует <c>--no-restore</c>.</summary>
    public bool Restore { get; init; } = true;

    /// <summary>Папка, из которой вызвали сборку: проекты видят её как MSBuildStartupDirectory. Пусто: папка проекта.</summary>
    public string Cwd { get; init; } = "";

    /// <summary>Подробность вывода dotnet build, <c>minimal</c> или <c>quiet</c>. Пусто: такой вывод не нужен.</summary>
    public string Verbosity { get; init; } = "";

    public System.Diagnostics.Stopwatch Watch { get; } = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Закончить вывод итогом, как dotnet build.</summary>
    public bool Summary { get; init; }

    /// <summary>Не верить записям о прошлых сборках и выполнить все цели.</summary>
    public bool Fresh { get; init; }

    /// <summary>Программа, которую цели вызывают вместо csc. Пусто: компилирует csc из SDK.</summary>
    public string Compiler { get; init; } = "";
}

/// <summary>Собранный проект в одном target framework.</summary>
/// <param name="OutputDirectory">Полная папка с результатом: из неё можно запускать программу или тесты.</param>
/// <param name="Assembly">Главная сборка в этой папке.</param>
internal sealed record BuiltProject(string Project, string Framework, string OutputDirectory, string Assembly);

/// <summary>
/// Ответ движка. Ровно одно из трёх: папки готовы (<see cref="Projects"/>), в коде или проекте ошибка (<see cref="IsFailed"/>),
/// движок отказался (<see cref="Refusal"/>). После отказа вызывающий обязан запустить стоковый <c>dotnet build</c>:
/// содержимое папок до него не определено, и считать их готовыми нельзя.
/// </summary>
internal sealed record BuildAnswer
{
    public BuiltProject[] Projects { get; init; } = [];

    /// <summary>Сообщения компилятора и целей в виде, который печатает MSBuild.</summary>
    public string Output { get; init; } = "";

    /// <summary>Вывод целиком, как у команды dotnet, если его просили.</summary>
    public string Console { get; init; } = "";

    public bool IsFailed { get; init; }

    /// <summary>Почему движок не взялся за сборку: причина и проект.</summary>
    public string? Refusal { get; init; }

    /// <summary>Что пришлось сделать: ничего, скомпилировать и скопировать или выполнить цели, и почему.</summary>
    public string Work { get; init; } = "";
}

/// <summary>Замена MSBuild. Успех значит, что выходные папки полны и соответствуют нынешним исходникам.</summary>
internal interface IBuildEngine
{
    /// <exception cref="OperationCanceledException">Запрос отменён. Следующая сборка доделает начатое.</exception>
    BuildAnswer Build(BuildOrder order, CancellationToken cancellationToken);
}
