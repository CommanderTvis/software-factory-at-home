using System.Security;
using System.Text;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Повторяет задачи пакетов, которые дорабатывают сборку сразу после компиляции. Что такая задача читает, известно из её кода, см.
/// <c>Knowledge.IsStep</c>. Выполняет её процесс с целями, маленьким проектом из одной задачи.
/// </summary>
internal sealed class Steps(Hosts hosts, string directory, string root, IReadOnlyDictionary<string, string> environment)
{
    /// <summary>Дорабатывает только что скомпилированную сборку.</summary>
    /// <param name="reference">Где взять ссылку, которой на месте ещё нет.</param>
    /// <returns>Почему не вышло или null. Сборка тогда не тронута.</returns>
    public string? Run(HostStep step, Func<string, string> reference, CancellationToken cancellationToken)
    {
        // Задача работает с отдельной копией: если движок убьют на середине, на месте останется целый файл.
        var folder = Directory.CreateDirectory(Path.Combine(directory, "steps", Guid.NewGuid().ToString("N"))).FullName;
        var answerPath = hosts.NewAnswer();
        try
        {
            var copy = Path.Combine(folder, Path.GetFileName(step.Target));
            var project = Path.Combine(folder, "step.proj");
            File.WriteAllText(project, Text(step, copy, reference));
            var answer = hosts.Use(environment, Path.GetDirectoryName(step.Project)!, process =>
            {
                File.Copy(step.Target, copy, overwrite: true);
                var traces = process.NewTrace();
                var answer = process.Ask(new HostOrder { Op = "build", Answer = answerPath, Projects = [project], Trace = HostProcess.Tracer is null ? "" : traces, Root = root }, cancellationToken);
                if (process.IsAlive)
                    process.Traces(traces);
                return answer;
            }, cancellationToken);
            // Предупреждение стоковая сборка напечатала бы от имени самого проекта.
            if (answer.Error is not null || !answer.IsSuccess || answer.Messages.Length > 0)
                return $"the task {step.Task} did not repeat: {answer.Error ?? answer.Messages.FirstOrDefault()}";
            File.Copy(copy, step.Target, overwrite: true);
            return null;
        }
        finally
        {
            File.Delete(answerPath);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Text(HostStep step, string copy, Func<string, string> reference)
    {
        var text = new StringBuilder("<Project DefaultTargets=\"Step\">\n");
        text.Append($"  <UsingTask TaskName=\"{Value(step.Task)}\" AssemblyFile=\"{Value(step.Assembly)}\" />\n  <Target Name=\"Step\">\n    <{step.Task[(step.Task.LastIndexOf('.') + 1)..]}");
        foreach (var parameter in step.Parameters)
        {
            var values = parameter.Skip(1).Select(value => value == step.Target ? copy : Path.IsPathRooted(value) ? reference(value) : value);
            text.Append($"\n        {parameter[0]}=\"{string.Join(';', values.Select(Value))}\"");
        }
        return text.Append(" />\n  </Target>\n</Project>\n").ToString();
    }

    /// <summary>Значение, в котором MSBuild не увидит ничего своего.</summary>
    private static string Value(string value)
    {
        var text = new StringBuilder();
        foreach (var letter in value)
            text.Append("%$@();'*?".Contains(letter) ? $"%{(int)letter:X2}" : letter.ToString());
        return SecurityElement.Escape(text.ToString());
    }
}
