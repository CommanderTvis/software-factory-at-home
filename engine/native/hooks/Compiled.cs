using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Sfah.Native;

/// <summary>
/// Сборки SDK, скомпилированные в эту программу. MSBuild и задачи спрашивают о них среду выполнения: где лежит сборка, загрузить такую-то.
/// У программы в машинном коде ответа нет, поэтому отвечают эти методы: то же, что ответила бы среда выполнения.
/// </summary>
public static class Compiled
{
    /// <summary>По SHA-256 файла: имя сборки внутри программы.</summary>
    private static Dictionary<string, string> s_names = [];

    /// <summary>По имени сборки внутри программы: путь от папки SDK, с прямыми чертами.</summary>
    private static Dictionary<string, string> s_paths = [];

    private static string s_sdk = "";
    private static readonly ConcurrentDictionary<string, Assembly?> s_found = new(StringComparer.Ordinal);
    private static string? s_runtime;

    /// <summary>Чего программа в машинном коде не может.</summary>
    public static Action<string> Miss { get; set; } = static _ => { };

    public static void Use(string sdk, Dictionary<string, string> names, Dictionary<string, string> paths) => (s_sdk, s_names, s_paths) = (sdk, names, paths);

    public static string Location(Assembly assembly) =>
        assembly.Location is { Length: > 0 } location ? location
        : assembly.GetName().Name is { } name && s_paths.TryGetValue(name, out var path) ? s_sdk + path.Replace('/', Path.DirectorySeparatorChar)
        : assembly == typeof(object).Assembly || assembly.GetName().Name is { } known && File.Exists(RuntimeDirectory() + known + ".dll") ? RuntimeDirectory() + assembly.GetName().Name + ".dll"
        : "";

    public static string ModuleFile(Module module) => Location(module.Assembly);

    /// <summary>Папка среды выполнения, на которой работает MSBuild этого SDK. С чертой на конце.</summary>
    public static string RuntimeDirectory() => s_runtime ??= FindRuntime();

    private static string FindRuntime()
    {
        var major = Path.GetFileName(Path.TrimEndingDirectorySeparator(s_sdk)).Split('.')[0] + ".";
        var shared = Path.GetFullPath(Path.Combine(s_sdk, "..", "..", "shared", "Microsoft.NETCore.App"));
        return Directory.GetDirectories(shared).Where(folder => Path.GetFileName(folder).StartsWith(major, StringComparison.Ordinal) && !Path.GetFileName(folder).Contains('-'))
            .OrderByDescending(folder => Version.Parse(Path.GetFileName(folder))).First() + Path.DirectorySeparatorChar;
    }

    public static Assembly LoadFrom(string path)
    {
        if (s_found.GetOrAdd(Path.GetFullPath(path), Find) is { } assembly)
            return assembly;
        Miss($"loads {Path.GetFileNameWithoutExtension(path)}");
        throw new BadImageFormatException(null, path);
    }

    /// <summary>Сборка с задачами. Если в программе её нет, MSBuild после этой ошибки прочитает только описания задач, а выполнит их в другом процессе.</summary>
    public static Assembly LoadTasks(object loader, string path) => s_found.GetOrAdd(Path.GetFullPath(path), Find) ?? throw new BadImageFormatException(null, path);

    /// <param name="loader">Контекст среды выполнения или загрузчик MSBuild: сборки в программе одни на всех.</param>
    public static Assembly LoadFromContext(object loader, string path) => LoadFrom(path);

    /// <summary>
    /// Сборку, которой в программе нет, MSBuild сам отдаёт отдельному процессу, но предупреждает, что описание задачи неудачно. У стокового MSBuild она
    /// загрузилась бы, поэтому предупреждения нет и здесь.
    /// </summary>
    public static void Warn(Delegate log, string text, object[] arguments)
    {
        if (text != "AssemblyLoad_Warning")
            log.DynamicInvoke(text, arguments);
    }

    /// <summary>MSBuild запускают из папки SDK, и рядом с собой он находит свои файлы.</summary>
    public static string BaseDirectory() => s_sdk;

    public static string? ProcessPath() => Path.GetFullPath(Path.Combine(s_sdk, "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    /// <summary>Есть ли эта сборка в программе.</summary>
    public static bool Has(string path) => s_found.GetOrAdd(Path.GetFullPath(path), Find) is not null;

    /// <summary>
    /// Свободные узлы прошлых сборок MSBuild ищет среди процессов по имени и узнаёт своих по приветствию. У наших узлов и узлов на среде выполнения оно
    /// должно отличаться, иначе чужая задача попала бы в узел, который её не загрузит.
    /// </summary>
    [ThreadStatic]
    private static bool t_isOurs;

    /// <summary>Узел, который сейчас ищет или запускает этот поток, работает в машинном коде.</summary>
    public static bool IsOurs { get => t_isOurs; set => t_isOurs = value; }

    /// <summary>Этот процесс — сам такой узел.</summary>
    public static bool IsNode { get; set; }

    /// <summary>Переменная окружения, из которой MSBuild составляет приветствие.</summary>
    public static string? Greeting(string name) => Environment.GetEnvironmentVariable(name) + (IsNode || t_isOurs ? "-native" : "");

    public static AssemblyName NameOf(string path)
    {
        using var file = new PEReader(File.OpenRead(path));
        if (!file.HasMetadata)
            throw new BadImageFormatException(null, path);
        var name = file.GetMetadataReader().GetAssemblyDefinition().GetAssemblyName();
        return name;
    }

    /// <summary>MSBuild выбирает по этому признаку обходные пути. Они не нужны: загрузку сборок исполняет <see cref="LoadFrom"/>.</summary>
    public static bool IsDynamicCodeSupported() => true;

    private static Assembly? Find(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(null, path);
        using var file = File.OpenRead(path);
        return s_names.TryGetValue(Convert.ToHexStringLower(SHA256.HashData(file)), out var name) ? Assembly.Load(new AssemblyName(name)) : null;
    }
}
