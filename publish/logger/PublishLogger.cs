using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;

namespace Sfah.Publish;

/// <summary>
/// Записывает о публикации то, чего не видно по диску: какие файлы проектов прочитаны, какие программы запущены, что скопировано
/// и какие предупреждения напечатаны. Строка файла: слово, табуляция, значение; переводы строк и черта в значении экранированы.
/// Последняя строка — finished: без неё запись неполна и негодна.
/// </summary>
public sealed partial class PublishLogger : INodeLogger
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private StreamWriter? _writer;

    public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Detailed;

    /// <summary>Путь файла записи.</summary>
    public string? Parameters { get; set; }

    public void Initialize(IEventSource source, int nodeCount) => Initialize(source);

    public void Initialize(IEventSource source)
    {
        // Так же поступает и BinaryLogger: без этой переменной MSBuild не сообщает об импортах.
        Environment.SetEnvironmentVariable("MSBUILDLOGIMPORTS", "1");
        _writer = new StreamWriter(Parameters ?? throw new LoggerException("no file"));
        source.AnyEventRaised += (_, one) => Write(one);
    }

    private void Write(BuildEventArgs one)
    {
        switch (one)
        {
            case ProjectImportedEventArgs { ImportedProjectFile: { Length: > 0 } file, ImportIgnored: false }:
                Add("import", file);
                break;
            case ProjectStartedEventArgs { ProjectFile: { Length: > 0 } project } started:
                Add("project", project);
                if (started.TargetNames?.Contains("Publish", StringComparison.OrdinalIgnoreCase) == true && started.Properties is { } properties)
                    foreach (DictionaryEntry pair in properties)
                        if (pair.Key is "PublishDir")
                            Add("publishdir", Path.GetFullPath(((string?)pair.Value ?? "").Replace('\\', '/'), Path.GetDirectoryName(project)!));
                break;
            case TaskStartedEventArgs { TaskName: { Length: > 0 } task } started:
                // Без пути неизвестно, чей это код: SDK, пакета или самого репозитория.
                Add("task", $"{task}\t{started.TaskAssemblyLocation}");
                break;
            case TaskCommandLineEventArgs { CommandLine: { Length: > 0 } line } command:
                Add("command", command.TaskName + "\t" + line);
                if (command.TaskName is "Csc" or "Vbc")
                    Add("compile", $"{command.ProjectFile}\t{line}");
                break;
            // Компилятор не запускался: с чем он работал, известно только с прошлого раза.
            case TargetSkippedEventArgs { TargetName: "CoreCompile", SkipReason: TargetSkipReason.OutputsUpToDate, ProjectFile: { Length: > 0 } project }:
                Add("skipped", project);
                break;
            case BuildWarningEventArgs warning:
                Add("warning", $"{Place(warning.File, warning.LineNumber, warning.ColumnNumber)}: {(warning.Subcategory is { Length: > 0 } kind ? kind + " " : "")}warning {warning.Code}: {warning.Message}{(warning.ProjectFile is { Length: > 0 } owner ? $" [{owner}]" : "")}");
                break;
            // Пропущенный файл лежит в папке по праву, хотя сейчас его никто не писал. Текст сообщения переведён, поэтому берутся только имена в кавычках.
            case BuildMessageEventArgs { SenderName: "Copy", Message: { } message }:
                foreach (Match name in Quoted().Matches(message))
                    Add("copy", name.Groups[1].Value);
                break;
            case BuildFinishedEventArgs finished:
                Add(finished.Succeeded ? "finished" : "failed", "");
                break;
        }
    }

    private static string Place(string? file, int line, int column) => string.IsNullOrEmpty(file) ? "MSBUILD" : line > 0 ? $"{file}({line},{column})" : file;

    private void Add(string kind, string value)
    {
        var line = kind + "\t" + value.Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n");
        if (_seen.Add(line))
            _writer!.Write(line + "\n");
    }

    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex Quoted();

    public void Shutdown() => _writer?.Dispose();
}
