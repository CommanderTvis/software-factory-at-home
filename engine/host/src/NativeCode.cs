using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

namespace Sfah.Engine;

/// <summary>
/// Движок, скомпилированный заранее вместе с MSBuild и задачами самого SDK (<c>engine/native</c>). Чужие задачи он загрузить не может, и их выполняет
/// стоковый узел MSBuild на среде выполнения. Если не обойтись и этим, процесс называет причину и завершается, а сборку повторяет движок с IL.
/// </summary>
internal static class NativeCode
{
    /// <summary>Есть ли файл сборки в этой программе. null: движок сам работает на среде выполнения.</summary>
    public static Func<string, bool>? Has { get; set; }

    /// <summary>Поток ищет узел в машинном коде или закончил искать.</summary>
    public static Action<bool>? Mark { get; set; }

    /// <summary>Чужие сборки, задачи которых ушли в процесс со средой выполнения.</summary>
    private static readonly ConcurrentDictionary<string, bool> s_foreign = new(StringComparer.Ordinal);

    private static string? s_answer;
    private static string? s_reason;

    /// <summary>Причина, по которой в машинном коде нельзя собрать ничего.</summary>
    private static string? s_refusal;

    /// <summary>
    /// С этими ошибками заканчивается сборка, когда машинному коду чего-то не хватило: задача или её фабрика не создались, задача упала, узел с ней
    /// завершился, функция свойства не нашлась. Так же ошибаются и сами проекты, тогда повтор лишь подтвердит ошибку.
    /// </summary>
    private static readonly string[] s_suspicious = ["MSB3755", "MSB4018", "MSB4026", "MSB4027", "MSB4028", "MSB4036", "MSB4060", "MSB4061", "MSB4062", "MSB4063", "MSB4131", "MSB4175", "MSB4184", "MSB4185", "MSB4186", "MSB4216", "MSB4217", "MSB4236"];

    public static void Refuse(string reason) => s_refusal = reason;

    public static void Begin(string answer)
    {
        s_foreign.Clear();
        s_answer = answer;
        if (s_refusal is { } reason)
            Miss(reason);
    }

    /// <summary>В машинном коде не получилось. Получив такой ответ, воркер сразу завершает и этот процесс, и узлы с задачами.</summary>
    public static void Miss(string reason)
    {
        // До первой сборки причину ещё некому сообщить.
        if (s_answer is not { } answer)
        {
            s_refusal ??= reason;
            return;
        }
        if (Interlocked.CompareExchange(ref s_reason, reason, null) is null)
        {
            using (var file = File.Create(answer))
                JsonSerializer.Serialize(file, new HostAnswer { Missed = reason }, HostJson.Default.HostAnswer);
            Program.Finish(answer);
        }
        Thread.Sleep(Timeout.Infinite);
    }

    public static HostAnswer Check(HostAnswer answer)
    {
        if (Has is null)
            return answer;
        if (s_reason is not null)
            Thread.Sleep(Timeout.Infinite);
        if (answer.Error is { } error)
            Miss(error.Split(':')[0]);
        if (!answer.IsSuccess && s_suspicious.FirstOrDefault(code => answer.Messages.Any(text => text.Contains(code, StringComparison.Ordinal))) is { } code)
            Miss($"error {code}");
        s_answer = null;
        return answer with { Foreign = [.. s_foreign.Keys.Select(path => Path.GetFileNameWithoutExtension(path)).Distinct().Order(StringComparer.Ordinal)] };
    }

    /// <summary>Своя ли это задача. Для задач с Runtime="NET" MSBuild называет узел прямо, и это узел того же SDK.</summary>
    private static bool IsOurs(in TaskHostParameters parameters, string assembly) =>
        Path.TrimEndingDirectorySeparator(parameters.MSBuildAssemblyPath ?? "") is var asked
        && (asked.Length == 0 || asked == Path.TrimEndingDirectorySeparator(BuildEnvironmentHelper.Instance.CurrentMSBuildToolsDirectory)) && Has!(assembly);

    private static TaskHostParameters Ours(in TaskHostParameters parameters) =>
        new(parameters.Runtime, parameters.Architecture, parameters.DotnetHostPath, Path.GetDirectoryName(Environment.ProcessPath)!, parameters.TaskHostFactoryExplicitlyRequested);

#if NET11_0_OR_GREATER
    /// <summary>
    /// Сюда engine/weave направляет вызов MSBuild, который выбирает процесс для задачи. Задача самого SDK попадает в такую же программу в машинном коде,
    /// чужая — туда, куда послал бы её MSBuild.
    /// </summary>
    public static bool Acquire(NodeProviderOutOfProcTaskHost nodes, TaskHostNodeKey key, INodePacketFactory factory, INodePacketHandler handler, TaskHostConfiguration configuration,
        in TaskHostParameters parameters, bool converts, out bool cannotConvert, out int process, out bool isNew, out NodeProviderOutOfProcBase.NodeContext connection)
    {
        if (IsOurs(parameters, configuration.TaskLocation))
        {
            Mark!(true);
            try
            {
                return nodes.AcquireAndSetUpHost(key, factory, handler, configuration, Ours(parameters), converts, out cannotConvert, out process, out isNew, out connection);
            }
            finally
            {
                Mark(false);
            }
        }
        s_foreign.TryAdd(configuration.TaskLocation, true);
        return nodes.AcquireAndSetUpHost(key, factory, handler, configuration, parameters, converts, out cannotConvert, out process, out isNew, out connection);
    }
#else
    private static readonly System.Reflection.FieldInfo s_key = typeof(TaskHostTask).GetField("_taskHostNodeKey", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        ?? throw new MissingFieldException("TaskHostTask", "_taskHostNodeKey");

    /// <summary>
    /// Сюда engine/weave направляет вызов MSBuild, который выбирает процесс для задачи. Задача самого SDK попадает в такую же программу в машинном коде,
    /// чужая — туда, куда послал бы её MSBuild. MSBuild 10 различает узлы только номером потока сборки, поэтому у наших узлов номера свои.
    /// </summary>
    public static bool Acquire(NodeProviderOutOfProcTaskHost nodes, TaskHostNodeKey key, INodePacketFactory factory, INodePacketHandler handler, TaskHostConfiguration configuration,
        in TaskHostParameters parameters, out int process, out bool isNew)
    {
        if (IsOurs(parameters, configuration.TaskLocation))
        {
            key = key with { NodeId = key.NodeId + 1_000_000 };
            s_key.SetValue(handler, key);
            Mark!(true);
            try
            {
                return nodes.AcquireAndSetUpHost(key, factory, handler, configuration, Ours(parameters), out process, out isNew);
            }
            finally
            {
                Mark(false);
            }
        }
        s_foreign.TryAdd(configuration.TaskLocation, true);
        return nodes.AcquireAndSetUpHost(key, factory, handler, configuration, parameters, out process, out isNew);
    }
#endif
}
