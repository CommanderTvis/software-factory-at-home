using Microsoft.CodeAnalysis;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>Команда csc из событий MSBuild: её аргументы и файлы, которые она читает и пишет.</summary>
internal static class CompilationReader
{
    private static readonly string[] Written = ["/out:", "/refout:", "/pdb:", "/doc:", "/errorlog:"];

    public static Compilation Read(HostCompilation compilation, string compiler)
    {
        // Путь программы MSBuild пишет без кавычек, даже когда в нём пробел.
        var command = compilation.Command.TrimStart();
        var program = new[] { compiler, $"\"{compiler}\"" }.FirstOrDefault(name => compiler.Length > 0 && command.StartsWith(name + " ", StringComparison.Ordinal));
        var isOurs = program is not null;
        var all = CommandLineParser.SplitCommandLineIntoArguments(command[(program?.Length ?? 0)..], removeHashComments: false);
        // У стокового csc перед аргументами стоит ещё и dotnet exec.
        string[] args = isOurs ? [.. all] : [.. all.SkipWhile(arg => !arg.Equals("/noconfig", StringComparison.OrdinalIgnoreCase))];
        var (inputs, outputs) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        string assembly = "", reference = "";
        foreach (var quoted in args)
        {
            // Сами аргументы остаются в кавычках: без них csc разделил бы путь с запятой.
            var arg = Unquote(quoted);
            if (Written.FirstOrDefault(name => arg.StartsWith(name, StringComparison.OrdinalIgnoreCase)) is { } option)
            {
                var path = Full(option == "/errorlog:" ? arg[option.Length..].Split(',')[0] : arg[option.Length..], compilation.Directory);
                outputs.Add(path);
                if (option == "/out:")
                    assembly = path;
                else if (option == "/refout:")
                    reference = path;
                continue;
            }
            var colon = arg.StartsWith('/') || arg.StartsWith('-') ? arg.IndexOf(':') : -1;
            // Исходник на Linux тоже начинается с косой черты, и двоеточие в его пути ничего не значит.
            foreach (var value in new[] { arg, arg[(colon + 1)..], arg[(arg.IndexOf('=') + 1)..] }.Concat(colon > 0 ? arg[(colon + 1)..].Split([',', ';'], StringSplitOptions.RemoveEmptyEntries).Select(part => part[(part.IndexOf('=') + 1)..]) : []))
            {
                if (value.Length > 0 && Full(value, compilation.Directory) is { Length: > 0 } path && File.Exists(path))
                    inputs.Add(path);
            }
        }
        // Без /pdb отладочный файл ложится рядом.
        if (assembly.Length > 0)
            outputs.Add(Path.ChangeExtension(assembly, ".pdb"));
        return new Compilation(compilation.Project, compilation.Directory, args, isOurs, [.. inputs], [.. outputs], assembly, reference);
    }

    private static string Unquote(string arg) => arg.Replace("\"", "", StringComparison.Ordinal);

    private static string Full(string value, string directory)
    {
        try
        {
            return Path.GetFullPath(value, directory);
        }
        catch (ArgumentException)
        {
            return "";
        }
    }
}
