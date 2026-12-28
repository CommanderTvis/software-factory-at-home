// Общее для программ сборки, выпуска и проверок: запуск процессов, файлы, хеши. Подключается через #:include.
// Настройки ниже действуют на саму программу-скрипт. Она собирается без сервера компилятора и без sfah link пользователя.
// FileBasedProgramCanSkipMSBuild=false: иначе dotnet run после правки скрипта сам поднимает VBCSCompiler, и тот остаётся в памяти.
#:property PublishAot=false
#:property SfahDisabled=true
#:property UseSharedCompilation=false
#:property FileBasedProgramCanSkipMSBuild=false
// Host.cs подключают и программа, и несколько её частей, и компилятор видит его дважды.
#:property NoWarn=$(NoWarn);CS2002
#:include Provenance.cs

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

internal static class Host
{
    public static string Root => Provenance.Root;

    /// <summary>Расширение программ этой системы.</summary>
    public static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";

    /// <summary>Без узлов MSBuild и сервера компилятора, которые остались бы в памяти, и без подмены csc от sfah link.</summary>
    public static readonly string[] Frugal = ["-m:1", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true"];

    /// <summary>Тело программы: отказ печатается строкой, код выхода 1.</summary>
    public static int Script(Action body)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        // Консоль Windows по умолчанию не в UTF-8, и русский текст превратился бы в вопросы.
        if (OperatingSystem.IsWindows())
            Console.OutputEncoding = new UTF8Encoding(false);
        // Чтобы и запущенные отсюда сборки не оставили после себя сервер MSBuild.
        Environment.SetEnvironmentVariable("DOTNET_CLI_USE_MSBUILD_SERVER", "0");
        try
        {
            return Provenance.Run(body);
        }
        // Непойманная ошибка завершила бы процесс, не выполнив finally, и временные папки с демоном остались бы.
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>Путь внутри репозитория.</summary>
    public static string At(string path) => Path.GetFullPath(path, Root);

    /// <summary>Путь для свойства MSBuild: прямые черты понимают все системы, и в конце они не экранируют кавычку.</summary>
    public static string Slashes(string path) => path.Replace('\\', '/');

    /// <summary>Запускает программу, без <paramref name="directory"/> в корне репозитория. Вывод идёт на экран, ненулевой код — отказ.</summary>
    public static void Run(string program, IEnumerable<string> arguments, IEnumerable<(string Name, string Value)>? environment = null, string? directory = null)
    {
        using var process = Start(program, arguments, environment, redirect: false, directory);
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}");
    }

    /// <summary>То же, но возвращает вывод. Ошибки программы идут на экран.</summary>
    public static string Output(string program, params string[] arguments)
    {
        using var process = Start(program, arguments, null, redirect: true);
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? text : throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}");
    }

    private static Process Start(string program, IEnumerable<string> arguments, IEnumerable<(string Name, string Value)>? environment, bool redirect, string? directory = null)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory ?? Root, RedirectStandardOutput = redirect };
        if (redirect)
            start.StandardOutputEncoding = new UTF8Encoding(false);
        foreach (var (name, value) in environment ?? [])
            start.Environment[name] = value;
        try
        {
            return Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new Refusal($"не запустился {program}: {error.Message}. Инструменты ставит scripts/mise install, задачи запускает scripts/mise run");
        }
    }

    /// <summary>Хеш имён и содержимого. Имена берутся от <paramref name="from"/>, поэтому место репозитория на хеш не влияет.</summary>
    public static string Hash(string from, IEnumerable<string> files)
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, file) in files.Select(file => (Slashes(Path.GetRelativePath(from, file)), file)).OrderBy(f => f.Item1, StringComparer.Ordinal))
        {
            all.AppendData(Encoding.UTF8.GetBytes(name + "\n"));
            all.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return Convert.ToHexStringLower(all.GetHashAndReset());
    }

    /// <summary>Все файлы папки, кроме результатов сборки. Нет папки — нет файлов.</summary>
    public static IEnumerable<string> Sources(string directory) =>
        Files(directory).Where(file => !Path.GetRelativePath(directory, file).Split('/', '\\').Any(part => part is "bin" or "obj"));

    public static IEnumerable<string> Files(string directory) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories) : [];

    /// <summary>Копирует папку без вложенных папок и файлов с названными именами. Время файлов и ссылки сохраняются.</summary>
    public static void Copy(string source, string target, params string[] except)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos().Where(entry => !except.Contains(entry.Name)))
        {
            var copy = Path.Combine(target, entry.Name);
            if (entry.LinkTarget is { } link)
                _ = entry is DirectoryInfo ? Directory.CreateSymbolicLink(copy, link) : File.CreateSymbolicLink(copy, link);
            else if (entry is DirectoryInfo)
                Copy(entry.FullName, copy, except);
            else
                File.Copy(entry.FullName, copy);
        }
    }

    /// <summary>
    /// Удаляет папку целиком, вместе с занятыми и доступными только для чтения файлами: такие git держит в .git/objects.
    /// У ссылки на папку удаляется сама ссылка, а не то, куда она ведёт.
    /// </summary>
    public static void Delete(string directory)
    {
        if (new DirectoryInfo(directory) is { LinkTarget: not null } link)
        {
            // Цель могла исчезнуть раньше самой ссылки: `lib64` в окружении Python ведёт в соседнюю `lib`.
            if (link.Exists)
                link.Delete();
            else
                File.Delete(directory);
            return;
        }
        if (!Directory.Exists(directory))
            return;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().ToList())
        {
            if (entry is DirectoryInfo inner)
                Delete(inner.FullName);
            else
                Remove(entry.FullName);
        }
        Directory.Delete(directory);
    }

    /// <summary>
    /// Удаляет файл. Windows не даёт удалить файл работающей программы, например демона из artifacts/dist, но даёт его переименовать.
    /// Такой файл уходит в artifacts/trash, папку чистит следующая сборка.
    /// </summary>
    private static void Remove(string file)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(file);
            return;
        }
        try
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var trash = Directory.CreateDirectory(At("artifacts/trash")).FullName;
            File.Move(file, Path.Combine(trash, Guid.NewGuid().ToString("N")));
        }
    }

    /// <summary>Удаляет то, что держали программы прошлых сборок. Ещё занятое остаётся до следующего раза.</summary>
    public static void EmptyTrash()
    {
        foreach (var file in Files(At("artifacts/trash")).ToList())
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Делает содержимое папки равным набору файлов: имя внутри неё и откуда взять. Совпавшие файлы не трогает.</summary>
    public static void Mirror(IReadOnlyDictionary<string, string> files, string target)
    {
        var wanted = files.ToDictionary(f => Path.GetFullPath(f.Key, target), f => f.Value);
        foreach (var extra in Files(target).Where(file => !wanted.ContainsKey(file)).ToList())
            Remove(extra);
        foreach (var (file, source) in wanted)
        {
            if (File.Exists(file))
            {
                if (File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(source)))
                    continue;
                // Новый файл, а не запись в старый: старый может выполняться.
                Remove(file);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(source, file);
        }
        foreach (var directory in Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
    }
}
