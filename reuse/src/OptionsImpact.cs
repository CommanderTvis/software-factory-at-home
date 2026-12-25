using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Reuse;

/// <summary>Что придётся повторить из-за разницы в настройках компиляции. Значения упорядочены.</summary>
internal enum Impact
{
    /// <summary>Только фильтрация. Ссылочная сборка та же.</summary>
    Report,

    /// <summary>Диагностики те же, но optimize записан в атрибуте ссылочной сборки.</summary>
    Reference,

    /// <summary>Файлы со словом unsafe.</summary>
    Unsafe,

    Everything,
}

internal static class OptionsImpact
{
    /// <summary>Перечислены настройки с известным влиянием. Любая другая разница требует полной проверки.</summary>
    public static Impact Compare(CSharpCompilation root, CSharpCompilation next)
    {
        var (from, to) = (root.Options, next.Options);
        if (from.Equals(to))
            return Impact.Report;
        var rest = to
            .WithGeneralDiagnosticOption(from.GeneralDiagnosticOption)
            .WithSpecificDiagnosticOptions(from.SpecificDiagnosticOptions)
            .WithWarningLevel(from.WarningLevel)
            .WithReportSuppressedDiagnostics(from.ReportSuppressedDiagnostics)
            .WithSyntaxTreeOptionsProvider(from.SyntaxTreeOptionsProvider)
            .WithOptimizationLevel(from.OptimizationLevel)
            .WithConcurrentBuild(from.ConcurrentBuild);
        if (!SameGenerated(root, next))
            return Impact.Everything;
        if (rest.Equals(from))
            return from.OptimizationLevel == to.OptimizationLevel ? Impact.Report : Impact.Reference;
        return rest.WithAllowUnsafe(from.AllowUnsafe).Equals(from) ? Impact.Unsafe : Impact.Everything;
    }

    /// <summary>Единственная запись .editorconfig, которую читает связывание: в сгенерированных файлах nullable выключен.</summary>
    private static bool SameGenerated(CSharpCompilation root, CSharpCompilation next)
    {
        var (from, to) = (root.Options.SyntaxTreeOptionsProvider, next.Options.SyntaxTreeOptionsProvider);
        return ReferenceEquals(from, to) || next.SyntaxTrees.All(tree =>
            (from?.IsGenerated(tree, default) ?? GeneratedKind.Unknown) == (to?.IsGenerated(tree, default) ?? GeneratedKind.Unknown));
    }
}
