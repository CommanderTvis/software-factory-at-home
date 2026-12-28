using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>Проекты, про которые спрашивают, без сборки и без восстановленных пакетов.</summary>
/// <param name="Projects">Полные пути к .csproj.</param>
/// <param name="Properties">Глобальные свойства, как <c>-p:имя=значение</c>.</param>
/// <param name="Environment">Окружение того, кто спрашивает: проекты видят его как свойства.</param>
internal sealed record EvaluationOrder(string[] Projects, IReadOnlyDictionary<string, string> Properties, IReadOnlyDictionary<string, string> Environment);

/// <summary>Элемент проекта: имя и метаданные, кроме тех, что выводятся из пути.</summary>
internal sealed record ProjectItem(string Include, IReadOnlyDictionary<string, string> Metadata);

/// <summary>То, что нужно восстановлению пакетов в одном target framework. Списки те же, что получает NuGet.</summary>
internal sealed record FrameworkPackages
{
    public required string Framework { get; init; }

    /// <summary>Свойства этого вычисления из <see cref="ProjectPackages.PropertyNames"/>.</summary>
    public required IReadOnlyDictionary<string, string> Properties { get; init; }

    public required ProjectItem[] PackageReferences { get; init; }
    public required ProjectItem[] PackageVersions { get; init; }
    public required ProjectItem[] PackageDownloads { get; init; }
    public required ProjectItem[] FrameworkReferences { get; init; }
    public required ProjectItem[] ProjectReferences { get; init; }
    public required ProjectItem[] PrunedPackages { get; init; }
    public required ProjectItem[] AuditSuppressions { get; init; }
}

/// <summary>Один проект глазами восстановления.</summary>
internal sealed record ProjectPackages
{
    /// <summary>Свойства, которые читает NuGet и которые возвращаются в <see cref="Properties"/>.</summary>
    public static readonly string[] PropertyNames =
    [
        "TargetFramework", "TargetFrameworks", "TargetFrameworkMoniker", "TargetFrameworkIdentifier", "TargetFrameworkVersion", "TargetPlatformMoniker", "TargetPlatformIdentifier",
        "TargetPlatformVersion", "TargetPlatformMinVersion", "RestoreProjectStyle", "AssetTargetFallback", "PackageTargetFallback", "RuntimeIdentifier", "RuntimeIdentifiers", "RuntimeSupports",
        "RuntimeIdentifierGraphPath", "MSBuildProjectExtensionsPath", "RestoreOutputPath", "RestoreSources", "RestoreAdditionalProjectSources", "RestorePackagesPath", "RestoreFallbackFolders",
        "RestoreAdditionalProjectFallbackFolders", "RestoreAdditionalProjectFallbackFoldersExcludes", "RestoreConfigFile", "RestoreRootConfigDirectory", "RestorePackagesWithLockFile",
        "NuGetLockFilePath", "RestoreLockedMode", "ManagePackageVersionsCentrally", "_CentralPackageVersionsEnabled", "CentralPackageFloatingVersionsEnabled",
        "CentralPackageVersionOverrideEnabled", "CentralPackageTransitivePinningEnabled", "RestoreEnablePackagePruning", "RestoreUseLegacyDependencyResolver",
        "RestoreEnableAnalyzerAssets", "RestoreLegacyPackagesDirectory", "RestoreDoNotWriteDependencyGraphSpec", "ValidateRuntimeIdentifierCompatibility",
        "NuGetAudit", "NuGetAuditLevel", "NuGetAuditMode", "SdkAnalysisLevel", "UsingMicrosoftNETSdk", "NETCoreSdkVersion", "TreatWarningsAsErrors", "WarningsAsErrors",
        "WarningsNotAsErrors", "NoWarn", "AssemblyName", "PackageId", "Version", "PackageVersion",
        "_OutputSources", "_OutputPackagesPath", "_OutputFallbackFolders", "_OutputConfigFilePaths",
    ];

    public required string Project { get; init; }

    /// <summary>Свойства внешнего вычисления, без выбранного target framework.</summary>
    public required IReadOnlyDictionary<string, string> Properties { get; init; }

    public required FrameworkPackages[] Frameworks { get; init; }

    /// <summary>Источники, папка пакетов и файлы настроек после всех правил NuGet, вместе с nuget.config.</summary>
    public string[] Sources => List("_OutputSources");
    public string PackagesPath => Properties.GetValueOrDefault("_OutputPackagesPath", "");
    public string[] FallbackFolders => List("_OutputFallbackFolders");
    public string[] ConfigFiles => List("_OutputConfigFilePaths");

    /// <summary>Файлы, из которых получен ответ: он верен, пока они не изменились.</summary>
    public required string[] Imports { get; init; }

    private string[] List(string name) => Properties.GetValueOrDefault(name, "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Вычисление проектов тем же MSBuild, что в SDK, но в готовом процессе.</summary>
internal interface IProjectEvaluator
{
    /// <summary>Пакеты, источники и target framework проектов. Порядок ответа тот же, что в запросе.</summary>
    /// <exception cref="InvalidOperationException">Проект не вычислился. Сообщение то же, что у MSBuild.</exception>
    ProjectPackages[] GetPackages(EvaluationOrder order, CancellationToken cancellationToken);

    /// <summary>Все свойства и элементы, как у <c>dotnet msbuild -getProperty -getItem</c>.</summary>
    HostEvaluation[] Evaluate(EvaluationOrder order, CancellationToken cancellationToken);
}
