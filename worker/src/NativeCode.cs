using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>
/// Воркер в машинном коде не может загрузить чужой IL. Анализаторы самого SDK скомпилированы вместе с ним, а проект с другими
/// компилирует <see cref="Helper"/>, такой же воркер со средой выполнения.
/// </summary>
internal static class NativeCode
{
    /// <summary>Скомпилированные вместе с воркером сборки: SHA-256 файла и имя. null, если воркер работает на среде выполнения и загружает любые.</summary>
    public static IReadOnlyDictionary<string, string>? Known { get; set; }

    /// <summary>Имя сборки внутри программы и настоящее, если они разные: имя в программе одно, а версий у сборки бывает несколько.</summary>
    public static IReadOnlyDictionary<string, string> Originals { get; set; } = new Dictionary<string, string>();

    /// <summary>С какими ещё сборками из <see cref="Known"/> скомпилирована сборка: SHA-256 файлов.</summary>
    public static IReadOnlyDictionary<string, string[]> Needs { get; set; } = new Dictionary<string, string[]>();

    /// <summary>Проверка обходного пути: с <c>SFAH_NATIVE_ANALYZERS=0</c> все анализаторы считаются чужими.</summary>
    private static readonly bool s_ignoresKnown = Environment.GetEnvironmentVariable("SFAH_NATIVE_ANALYZERS") == "0";

    /// <summary>Для теста: каждый проект считается таким, где анализатор не справился в машинном коде.</summary>
    public static bool IsFaulty { get; } = Environment.GetEnvironmentVariable("SFAH_NATIVE_FAULT") == "1";

    private static readonly ConcurrentDictionary<string, string?> s_strangers = new(StringComparer.Ordinal);

    /// <summary>Папка воркера. У программы в машинном коде у сборок нет места на диске.</summary>
    public static string Home => AppContext.BaseDirectory;

    /// <summary>Скомпилированная сборка вместо файла с тем же содержимым.</summary>
    public static Assembly? Find(string hash) => Known is { } known && known.TryGetValue(hash, out var name) ? Assembly.Load(new AssemblyName(name)) : null;

    /// <summary>
    /// Имя, под которым сборка лежит на диске. На эти три метода worker/known переводит вызовы во всех сборках программы: по имени Roslyn называет папку
    /// созданных файлов, а генераторы подписывают им код.
    /// </summary>
    public static AssemblyName NameOf(Assembly assembly)
    {
        var name = assembly.GetName();
        if (name.Name is { } inside && Originals.TryGetValue(inside, out var original))
            name.Name = original;
        return name;
    }

    public static string? FullNameOf(Assembly assembly) => NameOf(assembly).FullName;

    public static string? QualifiedNameOf(Type type)
    {
        var (name, inside, original) = (type.AssemblyQualifiedName, type.Assembly.FullName, FullNameOf(type.Assembly));
        return name is null || inside == original ? name : name.Replace(inside!, original, StringComparison.Ordinal);
    }

    /// <summary>Почему этот проект нельзя скомпилировать в машинном коде, или null.</summary>
    public static string? Refusal(CSharpCommandLineArguments parsed, string cwd, FileHashes hashes)
    {
        if (Known is not { } known || parsed.AnalyzerReferences.IsEmpty)
            return null;
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in parsed.AnalyzerReferences)
        {
            // О файле, которого нет, сообщит сам Roslyn, и сообщение от способа запуска не зависит.
            var path = Path.GetFullPath(reference.FilePath, cwd);
            if (!File.Exists(path))
                continue;
            var hash = hashes.Get(path).Hash;
            given.Add(hash);
            if (s_ignoresKnown || !known.ContainsKey(hash))
            {
                if (s_strangers.GetOrAdd(hash, _ => Describe(path, known)) is { } stranger)
                    return stranger;
            }
        }
        // Зависимость в программе выбрана заранее, а стоковый csc взял бы ту, что назвал проект.
        foreach (var hash in given)
        {
            if (Needs.GetValueOrDefault(hash)?.FirstOrDefault(need => !given.Contains(need)) is { } missing)
                return $"{Original(known[hash])} without its {Original(known[missing])}";
        }
        return null;
    }

    private static string Original(string name) => Originals.GetValueOrDefault(name, name);

    /// <summary>Переводы сообщений лежат в сателлитных сборках, а их машинному коду тоже не загрузить.</summary>
    public static string? LanguageRefusal(CSharpCommandLineArguments parsed)
    {
        var culture = parsed.PreferredUILang ?? CultureInfo.CurrentUICulture;
        return Known is null || culture.Equals(CultureInfo.InvariantCulture) || culture.TwoLetterISOLanguageName is "en" or "iv" ? null : $"messages in {culture.Name}";
    }

    /// <summary>Что в этой сборке пришлось бы выполнить. null, если Roslyn из неё ничего не создаст и другим она не нужна.</summary>
    private static string? Describe(string path, IReadOnlyDictionary<string, string> known)
    {
        try
        {
            using var file = new PEReader(File.OpenRead(path));
            var reader = file.GetMetadataReader();
            var name = reader.GetString(reader.GetAssemblyDefinition().Name);
            // Другая версия известной сборки: ею могут пользоваться остальные.
            if (known.Values.Select(Original).Contains(name, StringComparer.OrdinalIgnoreCase))
                return $"another version of {name}";
            return reader.TypeDefinitions.Any(type => reader.GetTypeDefinition(type).GetCustomAttributes().Any(IsExtension)) ? name : null;

            bool IsExtension(CustomAttributeHandle handle)
            {
                var constructor = reader.GetCustomAttribute(handle).Constructor;
                var type = constructor.Kind == HandleKind.MemberReference ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent : default;
                return type.Kind == HandleKind.TypeReference
                    && reader.GetString(reader.GetTypeReference((TypeReferenceHandle)type).Name) is "DiagnosticAnalyzerAttribute" or "GeneratorAttribute";
            }
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            // Не сборка .NET. Что о ней скажет Roslyn, зависит от того, как её загружали.
            return Path.GetFileName(path);
        }
    }
}

/// <summary>Анализатор или генератор не справился в машинном коде. Со средой выполнения он мог бы справиться, поэтому ответ не годится.</summary>
internal sealed class ForeignCodeException(Exception inner) : Exception($"{inner.GetType().Name}", inner);
