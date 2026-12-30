using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;

namespace Sfah.Worker;

/// <summary>Запрос демона. Кадр: длина (4 байта, little-endian) и JSON в UTF-8.</summary>
internal sealed record Request
{
    /// <summary><c>compile</c>, <c>check</c>, <c>verify</c>, <c>prepare</c>, <c>record</c>, <c>build</c>, <c>evaluate</c>, <c>packages</c>, <c>cancel</c>, <c>stats</c>, <c>trim</c>, <c>shed</c>, <c>collect</c> или <c>shutdown</c>.</summary>
    public required string Op { get; init; }

    /// <summary>Номер запроса. В <c>cancel</c> — номер того, который нужно прервать.</summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong? Id { get; init; }

    /// <summary>Аргументы csc, как их передал MSBuild.</summary>
    public string[] Args { get; init; } = [];

    public string Cwd { get; init; } = "";

    /// <summary>Корень worktree. Пути внутри него не влияют на ключ кэша.</summary>
    public string Root { get; init; } = "";

    /// <summary>Только фронтенд, без генерации кода.</summary>
    public bool Check { get; init; }

    /// <summary>Посчитать всё заново, минуя кэши.</summary>
    public bool NoCache { get; init; }

    public string TempDir { get; init; } = "";

    /// <summary>Решение или проект для <c>check</c> и <c>verify</c>. Пустая строка: искать вверх от Cwd. У <c>compile</c> — непустая, если сборку записывают.</summary>
    public string Target { get; init; } = "";

    public string Configuration { get; init; } = "Debug";

    /// <summary>Добавить к выводу время каждого проекта.</summary>
    public bool Verbose { get; init; }

    /// <summary>Записать ссылочную сборку в хранилище, даже если вызывающему нужны только диагностики.</summary>
    [JsonIgnore]
    public bool WantReference { get; init; }

    /// <summary>Ссылочную сборку в этом запросе никто не ждёт, и выпустить её можно после ответа.</summary>
    [JsonIgnore]
    public bool IsReferenceLate { get; init; }

    /// <summary>Файлы, о которых эта проверка уже спросила систему. Не задано: спрашивать каждый раз.</summary>
    [JsonIgnore]
    public CheckedFiles? Files { get; init; }

    /// <summary>Папка вне worktree, куда <c>verify</c> направил результаты. В каждом запуске она своя.</summary>
    [JsonIgnore]
    public string OutputRoot { get; init; } = "";

    /// <summary>Сколько работы на самом длинном пути от этого проекта до конца запроса.</summary>
    [JsonIgnore]
    public long Path { get; init; }

    public string? LibDir { get; init; }

    /// <summary>Не компилировать: взять из кэша или перенести из другого worktree, а если не выйдет, ответить <see cref="Response.IsPostponed"/>.</summary>
    [JsonIgnore]
    public bool IsReadyOnly { get; init; }

    /// <summary>Для <c>build</c>: свойства проекта, окружение того, кто просит, и программа вместо csc.</summary>
    public Dictionary<string, string> Properties { get; init; } = [];

    public Dictionary<string, string> Environment { get; init; } = [];
    public string Compiler { get; init; } = "";
    public bool NoRestore { get; init; }

    /// <summary>Для <c>build</c>: подробность вывода dotnet build, <c>minimal</c> или <c>quiet</c>, и нужен ли в конце итог. Пусто: вывод не нужен.</summary>
    public string Verbosity { get; init; } = "";

    public bool Summary { get; init; }

    /// <summary>Для <c>assist</c>: просьба воркера в машинном коде к помощнику.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Assist? Assist { get; init; }
}

internal sealed record Response
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";

    /// <summary>Воркер не смог выполнить запрос: вызывающий запускает стоковый csc.</summary>
    public string? Error { get; init; }

    public bool FromCache { get; init; }

    /// <summary>Готового результата нет, а компилировать запрос не разрешил.</summary>
    [JsonIgnore]
    public bool IsPostponed { get; init; }

    /// <summary>Ссылочная сборка проверенного проекта, адресованная содержимым.</summary>
    [JsonIgnore]
    public string? Reference { get; init; }

    /// <summary>Сборка, которую никто не ждал. Её выпустит запись в кэш, уже после ответа.</summary>
    [JsonIgnore]
    public Lazy<string?>? LateReference { get; init; }

    /// <summary>Атрибутов сборок с путём worktree никто не спрашивал: ответ годится и там, где этот путь другой.</summary>
    [JsonIgnore]
    public bool IsPortable { get; init; }

    /// <summary>Ошибки компилятора: по ним решается, что подтверждать.</summary>
    [JsonIgnore]
    public CheckErrors? Errors { get; init; }

    /// <summary>Файлы, которые создали генераторы при проверке. Проходу анализаторов нужны те же самые. Не заданы, если их не перенести.</summary>
    [JsonIgnore]
    public GeneratedFiles? Generated { get; init; }

    /// <summary>Файлы сборки записаны, а анализаторов ещё никто не спрашивал.</summary>
    [JsonIgnore]
    public bool IsDeferred { get; init; }

    /// <summary>Анализаторы повторены не целиком.</summary>
    [JsonIgnore]
    public bool IsReanalyzed { get; init; }

    /// <summary>Сколько проектов проверено и сколько из них взято из кэша.</summary>
    public int Projects { get; init; }

    public int CachedProjects { get; init; }

    /// <summary>Результат с кэшем и без него разошёлся. Верен тот, что без кэша, он и возвращён.</summary>
    public bool CacheMismatch { get; init; }

    /// <summary>
    /// Компилятор отказал, не назвав причины. Так бывает, если за долгую жизнь процесса испортилось состояние Roslyn
    /// или генератора. Демон повторит запрос в новом процессе.
    /// </summary>
    public bool Unexplained { get; init; }

    /// <summary>Проверены только изменённые файлы, остальное взято у ранее проверенного проекта.</summary>
    public bool Incremental { get; init; }

    /// <summary>Движок сборки отказался, и собирать должен стоковый MSBuild.</summary>
    public string? Refusal { get; init; }

    /// <summary>Вывод сборки целиком, как у команды dotnet, если его просили.</summary>
    public string Console { get; init; } = "";

    /// <summary>Что сделал движок сборки и почему.</summary>
    public string Work { get; init; } = "";

    public double Milliseconds { get; init; }
    public Stats? Stats { get; init; }

    /// <summary>Проекты, на которых упал помощник со средой выполнения. Об этих падениях демон узнаёт только отсюда.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Lost { get; init; }

    /// <summary>Проекты, которые MSBuild не смог подготовить, и зависящие от них.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SkippedProject[]? Skipped { get; init; }

    /// <summary>MSBuild не смог подготовить часть или все проекты.</summary>
    public bool PrepareFailed { get; init; }

    /// <summary>Сообщения об ошибках MSBuild, не отнесённые к одному проекту.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string PrepareErrors { get; init; } = "";

    /// <summary>Ответ на <c>assist</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Assisted? Assisted { get; init; }
}

/// <summary>Проект, который не удалось проверить из-за ошибки подготовки в MSBuild.</summary>
internal sealed record SkippedProject(string Project, string Reason);

/// <param name="Reports">Сообщения самих генераторов.</param>
internal sealed record GeneratedFiles(ImmutableArray<SyntaxTree> Trees, ImmutableArray<Diagnostic> Reports);

/// <param name="Files">Файлы с ошибками, с путями worktree.</param>
/// <param name="Lines">Сами ошибки, по порядку.</param>
/// <param name="HasPlaces">У каждой ошибки есть место в файле.</param>
internal sealed record CheckErrors(IReadOnlySet<string> Files, string[] Lines, bool IsDeclared, bool HasPlaces)
{
    /// <summary>Ошибки в разборе или в объявлениях: csc после них анализаторы не запускает.</summary>
    public bool StopsAnalyzers { get; init; }
}

internal sealed record Stats
{
    /// <summary>Занятые ядра вместе с MSBuild и стоковым csc и сколько проектов ждёт ядер.</summary>
    public double BusyCores { get; init; }

    public int WaitingProjects { get; init; }

    public long ManagedBytes { get; init; }
    /// <summary>Память процесса по версии системы: footprint на macOS, резидентный размер на остальных.</summary>
    public long WorkingSetBytes { get; init; }
    public long TreeHits { get; init; }
    public long TreeMisses { get; init; }
    public long MetadataHits { get; init; }
    public long MetadataMisses { get; init; }
    public long ResultHits { get; init; }
    public long ResultMisses { get; init; }
    public long Mismatches { get; init; }

    /// <summary>Корни в памяти и сколько проектов из разных worktree по ним проверяется.</summary>
    public int Roots { get; init; }

    public int RootUsers { get; init; }

    /// <summary>Сколько проверок прошло по корню.</summary>
    public long RootChecks { get; init; }

    /// <summary>Полные проверки по причинам, почему корень не помог.</summary>
    public IReadOnlyDictionary<string, long> FullChecks { get; init; } = new Dictionary<string, long>();

    /// <summary>Воркер в машинном коде, а не на среде выполнения.</summary>
    public bool IsNative { get; init; }

    /// <summary>Компиляции, которые воркер в машинном коде отдал помощнику, по причинам.</summary>
    public IReadOnlyDictionary<string, long> Helped { get; init; } = new Dictionary<string, long>();

    /// <summary>Движок сборки в машинном коде.</summary>
    public bool IsEngineNative { get; init; }

    /// <summary>Для чего ему понадобилась среда выполнения.</summary>
    public IReadOnlyDictionary<string, long> EngineHelped { get; init; } = new Dictionary<string, long>();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Response))]
internal sealed partial class ProtocolJson : JsonSerializerContext;

internal static class Frame
{
    private const int MaxLength = 256 * 1024 * 1024;

    public static Request? Read(Stream stream) => ReadBody(stream) is { } body ? JsonSerializer.Deserialize(body, ProtocolJson.Default.Request) : null;

    public static Response? ReadResponse(Stream stream) => ReadBody(stream) is { } body ? JsonSerializer.Deserialize(body, ProtocolJson.Default.Response) : null;

    private static byte[]? ReadBody(Stream stream)
    {
        Span<byte> header = stackalloc byte[4];
        if (stream.ReadAtLeast(header, 4, throwOnEndOfStream: false) < 4)
            return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaxLength)
            throw new InvalidDataException($"frame length {length}");
        var body = new byte[length];
        stream.ReadExactly(body);
        return body;
    }

    public static void Write(Stream stream, Response response) => WriteBody(stream, JsonSerializer.SerializeToUtf8Bytes(response, ProtocolJson.Default.Response));

    public static void Write(Stream stream, Request request) => WriteBody(stream, JsonSerializer.SerializeToUtf8Bytes(request, ProtocolJson.Default.Request));

    private static void WriteBody(Stream stream, byte[] body)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        stream.Write(header);
        stream.Write(body);
        stream.Flush();
    }
}
