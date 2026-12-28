using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Вывод команды dotnet для сборки, в которой цели не выполнялись. Когда они выполняются, то же печатает логгер самого MSBuild.
/// </summary>
internal static partial class StockConsole
{
    /// <param name="said">Что цели сказали в сборке, которую эта продолжает.</param>
    /// <param name="compiled">Строки компилятора из этой сборки.</param>
    public static string Compose(BuildOrder order, IReadOnlyCollection<HostLine> said, string compiled, bool isFailed = false)
    {
        if (order.Verbosity.Length == 0)
            return "";
        var isQuiet = order.Verbosity == "quiet";
        var text = new StringBuilder();
        if (order.Restore && !isQuiet)
            text.Append("  Determining projects to restore...\n  All projects are up-to-date for restore.\n");
        string[] fresh = [.. compiled.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => IsWarning().IsMatch(line) || IsError().IsMatch(line))];
        foreach (var line in fresh)
            text.Append(line).Append('\n');
        foreach (var line in said)
        {
            if (line.IsWarning)
                text.Append(line.Text).Append('\n');
            else if (!isQuiet)
                foreach (var part in line.Text.ReplaceLineEndings("\n").Split('\n'))
                    text.Append("  ").Append(part).Append('\n');
        }
        if (!order.Summary)
            return text.ToString();
        string[] warnings = [.. fresh.Where(line => !IsError().IsMatch(line)).Concat(said.Where(line => line.IsWarning).Select(line => line.Text))];
        string[] errors = [.. fresh.Where(line => IsError().IsMatch(line))];
        text.Append(isFailed ? "\nBuild FAILED.\n" : "\nBuild succeeded.\n");
        if (warnings.Length + errors.Length > 0)
            text.Append('\n');
        foreach (var line in warnings.Concat(errors))
            text.Append(line).Append('\n');
        text.Append(CultureInfo.InvariantCulture, $"    {warnings.Length} Warning(s)\n    {errors.Length} Error(s)\n");
        return text.Append(CultureInfo.InvariantCulture, $"\nTime Elapsed {order.Watch.Elapsed:hh\\:mm\\:ss\\.ff}\n").ToString();
    }

    [GeneratedRegex(@": warning [A-Za-z]*\d*: ")]
    private static partial Regex IsWarning();

    [GeneratedRegex(@": (fatal )?error [A-Za-z]*\d*: ")]
    private static partial Regex IsError();
}
