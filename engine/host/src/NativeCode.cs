using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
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

    /// <summary>Папка среды выполнения .NET и папка SDK для чтения метаданных скомпилированных встроенных задач.</summary>
    public static Func<string>? RuntimeDir { get; set; }

    public static string SdkDir { get; set; } = "";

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
        return answer with { Foreign = [.. s_foreign.Keys.Select(NameOf).Distinct().Order(StringComparer.Ordinal)] };
    }

    /// <summary>Сборку встроенной задачи MSBuild каждый раз называет случайным именем.</summary>
    private static string NameOf(string path) =>
        Path.GetFileNameWithoutExtension(path) is var name && name.EndsWith(".inline_task", StringComparison.Ordinal) ? "inline code" : name;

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

    // Встроенные задачи RoslynCodeTaskFactory: в машинном коде их сборку нельзя загрузить в процесс, поэтому она читается
    // через MetadataLoadContext ради описания параметров, а выполняется в отдельном узле на среде выполнения.

    private static readonly ConditionalWeakTable<Assembly, MetadataLoadContext> s_contexts = new();
    private static readonly ConcurrentBag<MetadataLoadContext> s_kept = [];

    public static bool ShouldCompileForOutOfProcess(IBuildEngine? buildEngine) => true;

    public static Assembly LoadTaskAssembly(string assemblyPath)
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void AddDir(string? dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;
            foreach (var dll in Directory.EnumerateFiles(dir, "*.dll"))
                byName.TryAdd(Path.GetFileName(dll), dll);
        }
        AddDir(RuntimeDir?.Invoke());
        AddDir(SdkDir);
        var manifest = assemblyPath + ".loadmanifest";
        if (File.Exists(manifest))
            foreach (var dir in File.ReadAllLines(manifest))
                AddDir(dir.Trim());
        AddDir(Path.GetDirectoryName(assemblyPath));
        byName[Path.GetFileName(assemblyPath)] = assemblyPath;
        var context = new MetadataLoadContext(new PathAssemblyResolver(byName.Values));
        s_kept.Add(context);
        var assembly = context.LoadFromAssemblyPath(assemblyPath);
        s_contexts.AddOrUpdate(assembly, context);
        return assembly;
    }

    private static bool IsMetadataType(Type? type) => type is not null && s_contexts.TryGetValue(type.Assembly, out _);

    public static object? CreateTaskInstance(Type type) => IsMetadataType(type) ? new MetadataTask(type) : Activator.CreateInstance(type);

    public static Type TaskTypeOf(object task) => task is MetadataTask stub ? stub.MetadataType : task.GetType();

    public static LoadedType LoadOutOfProcType(Type type, AssemblyLoadInfo assemblyLoadInfo, Assembly? loadedAssembly, Type? iTaskItemType, string? runtime, string? architecture, bool loadedViaMetadataLoadContext)
    {
        if (s_contexts.TryGetValue(type.Assembly, out var context))
        {
            iTaskItemType = context.LoadFromAssemblyName("Microsoft.Build.Framework").GetType("Microsoft.Build.Framework.ITaskItem")!;
            loadedViaMetadataLoadContext = true;
        }
        return new LoadedType(type, assemblyLoadInfo, loadedAssembly!, iTaskItemType!, runtime, architecture, loadedViaMetadataLoadContext);
    }

    public static OutputAttribute? GetOutputAttribute(MemberInfo member) =>
        IsMetadataType(member.DeclaringType)
            ? member.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "Microsoft.Build.Framework.OutputAttribute") ? new OutputAttribute() : null
            : member.GetCustomAttribute<OutputAttribute>();

    public static RequiredAttribute? GetRequiredAttribute(MemberInfo member) =>
        IsMetadataType(member.DeclaringType)
            ? member.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "Microsoft.Build.Framework.RequiredAttribute") ? new RequiredAttribute() : null
            : member.GetCustomAttribute<RequiredAttribute>();

    public static Type TaskPropertyType(PropertyInfo property)
    {
        var type = property.PropertyType;
        return IsMetadataType(type) ? ResolveRuntimeType(type) : type;
    }

    private static Type ResolveRuntimeType(Type type)
    {
        if (type.IsArray && type.GetElementType() is { } element)
            return ResolveRuntimeType(element) is var elem && elem == typeof(ITaskItem) ? typeof(ITaskItem[])
                : elem == typeof(string) ? typeof(string[])
                : elem == typeof(bool) ? typeof(bool[])
                : elem == typeof(int) ? typeof(int[])
                : elem == typeof(long) ? typeof(long[])
                : elem == typeof(double) ? typeof(double[])
                : elem == typeof(byte) ? typeof(byte[])
                : typeof(string[]);
        return type.FullName switch
        {
            "System.String" => typeof(string),
            "System.Boolean" => typeof(bool),
            "System.Byte" => typeof(byte),
            "System.SByte" => typeof(sbyte),
            "System.Int16" => typeof(short),
            "System.UInt16" => typeof(ushort),
            "System.Int32" => typeof(int),
            "System.UInt32" => typeof(uint),
            "System.Int64" => typeof(long),
            "System.UInt64" => typeof(ulong),
            "System.Single" => typeof(float),
            "System.Double" => typeof(double),
            "System.Decimal" => typeof(decimal),
            "System.Char" => typeof(char),
            "System.DateTime" => typeof(DateTime),
            "System.Object" => typeof(object),
            "Microsoft.Build.Framework.ITaskItem" => typeof(ITaskItem),
            "Microsoft.Build.Framework.ITaskItem2" => typeof(ITaskItem2),
            "Microsoft.Build.Framework.IBuildEngine" => typeof(IBuildEngine),
            "Microsoft.Build.Framework.ITaskHost" => typeof(ITaskHost),
            _ => typeof(string),
        };
    }

    /// <summary>Заглушка задачи для CreateTaskHostTaskForOutOfProcFactory: хранит только её тип из MetadataLoadContext.</summary>
    private sealed class MetadataTask(Type type) : ITask
    {
        public Type MetadataType { get; } = type;
        public IBuildEngine BuildEngine { get; set; } = null!;
        public ITaskHost HostObject { get; set; } = null!;
        public bool Execute() => throw new NotSupportedException("MetadataTask must run out-of-proc");
    }
}
