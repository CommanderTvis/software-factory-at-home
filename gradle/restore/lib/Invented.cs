// Выдуманные репозитории и сборка с ними: по числу-затравке всегда одни и те же. Всё, что умеет разрешение зависимостей, встречается здесь вперемешку.
#:include ../../../scripts/lib/Host.cs

using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

/// <param name="lab">Папка для зеркала: в ней по папке на узел.</param>
internal sealed class Invented(int seed, string lab)
{
    private static readonly string[] Groups = ["org.alpha", "org.beta", "com.gamma"];
    private static readonly string[] Versions = ["1.0", "1.1", "2.0", "2.1-rc1", "3.0"];
    /// <summary>Репозитории сборки. Последние два встречаются редко: недоступный ломает всё, что до него дошло.</summary>
    private static readonly string[] Hosts = ["open.lab", "second.lab", "moved.lab", "closed.lab", "header.lab", "closed.lab?", "broken.lab"];
    private const int Modules = 30;
    /// <summary>Версия, которой сначала нет: Republish кладёт её части модулей.</summary>
    private const string Newer = "3.1";
    private readonly Random random = new(seed);
    private int stamp;
    /// <summary>Что в репозитории закрыто для всей сборки: имена этих групп не должны до него дойти ни из одного проекта.</summary>
    private readonly Dictionary<string, Filter> wide = [];
    /// <summary>Репозитории каждого проекта по порядку и их фильтры.</summary>
    private readonly List<List<(string Host, Filter[] Filters)>> declared = [];

    private sealed record Filter(bool IsInclude, string Group)
    {
        public string Text => $"{(IsInclude ? "include" : "exclude")}Group '{Group}'";
        public bool Allows(string group) => group == Group == IsInclude;
    }

    private bool Chance(int percent) => random.Next(100) < percent;
    private T Pick<T>(IReadOnlyList<T> items) => items[random.Next(items.Count)];
    private static string Group(int module) => Groups[module % Groups.Length];
    private static string Name(int module) => $"m{module}";

    // Репозитории

    public void Repositories()
    {
        Host.Delete(lab);
        for (var module = 0; module < Modules; module++)
            foreach (var host in new[] { "open.lab", "second.lab", "closed.lab", "header.lab" }.Where(h => h == "open.lab" ? module != Modules - 1 : Chance(module == Modules - 1 ? 80 : 30)).ToArray())
                foreach (var version in Versions.Where(_ => Chance(98)).ToArray())
                    Publish(host, module, version);
        // Снимок есть у трёх модулей.
        for (var module = 0; module < 3; module++)
            Publish("open.lab", module, "4.0-SNAPSHOT");
        foreach (var version in new[] { "1.0", "2.0" })
            Bom(version);
        Lists();
    }

    /// <summary>Что изменилось в репозиториях между двумя сборками: новые версии, новый снимок, появился недостававший файл.</summary>
    public void Republish()
    {
        for (var module = 0; module < 3; module++)
            Publish("open.lab", module, "4.0-SNAPSHOT");
        for (var module = 0; module < Modules; module++)
            if (Chance(40))
                Publish("open.lab", module, Newer);
        Lists();
    }

    private void Write(string host, string path, byte[] bytes)
    {
        var file = Path.Combine(lab, host, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
        // Время у каждого файла своё и от запуска не зависит.
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(stamp++));
        File.WriteAllText(file + ".sha1", Convert.ToHexStringLower(SHA1.HashData(bytes)));
    }

    private static byte[] Jar(string text)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("text.txt", CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(text);
        }
        return bytes.ToArray();
    }

    /// <summary>Версия зависимости в описании модуля.</summary>
    private string Wanted() => random.Next(12) switch { 0 => "[1.0,2.0]", 1 => "[2.0,)", _ => Pick(Versions) };

    private void Publish(string host, int module, string version)
    {
        var (group, name) = (Group(module), Name(module));
        var isSnapshot = version.EndsWith("-SNAPSHOT", StringComparison.Ordinal);
        var folder = $"{group.Replace('.', '/')}/{name}/{version}";
        var file = $"{name}-{version}";
        if (isSnapshot)
        {
            var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(stamp);
            var number = stamp + 1;
            var value = $"4.0-{time:yyyyMMdd.HHmmss}-{number}";
            file = $"{name}-{value}";
            Write(host, $"{folder}/maven-metadata.xml", Encoding.UTF8.GetBytes($"<metadata><groupId>{group}</groupId><artifactId>{name}</artifactId><version>{version}</version><versioning><snapshot><timestamp>{time:yyyyMMdd.HHmmss}</timestamp><buildNumber>{number}</buildNumber></snapshot><lastUpdated>{time:yyyyMMddHHmmss}</lastUpdated></versioning></metadata>"));
        }
        // Зависимости идут только к модулям с большим номером, а изредка и назад: круги тоже бывают.
        var next = Enumerable.Range(0, random.Next(4)).Select(_ => Chance(5) ? random.Next(Modules) : random.Next(module, Modules)).Where(m => m != module).Distinct().ToArray();
        var hasModule = Chance(40);
        var pom = new StringBuilder();
        pom.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<project xmlns=\"http://maven.apache.org/POM/4.0.0\">\n");
        if (hasModule)
            pom.Append("  <!-- do_not_remove: published-with-gradle-metadata -->\n");
        var parent = !hasModule && Chance(30);
        if (parent)
        {
            Parent(host, group, version);
            pom.Append(CultureInfo.InvariantCulture, $"  <parent><groupId>{group}</groupId><artifactId>parent</artifactId><version>{version}</version></parent>\n");
        }
        else
            pom.Append(CultureInfo.InvariantCulture, $"  <groupId>{group}</groupId>\n  <version>{version}</version>\n");
        pom.Append(CultureInfo.InvariantCulture, $"  <artifactId>{name}</artifactId>\n");
        if (!hasModule && !isSnapshot && Chance(4))
            pom.Append(CultureInfo.InvariantCulture, $"  <distributionManagement><relocation><groupId>{Group((module + 1) % Modules)}</groupId><artifactId>{Name((module + 1) % Modules)}</artifactId></relocation></distributionManagement>\n");
        if (Chance(20))
            pom.Append(CultureInfo.InvariantCulture, $"  <dependencyManagement><dependencies><dependency><groupId>org.bom</groupId><artifactId>bom</artifactId><version>{Pick(["1.0", "2.0"])}</version><type>pom</type><scope>import</scope></dependency></dependencies></dependencyManagement>\n");
        pom.Append("  <dependencies>\n");
        foreach (var other in next)
        {
            var scope = Pick(["compile", "compile", "runtime", "test", "provided"]);
            var number = parent && Chance(40) ? "${shared.version}" : Wanted();
            var exclusion = Chance(15) ? $"<exclusions><exclusion><groupId>{Pick(Groups)}</groupId><artifactId>{(Chance(30) ? "*" : Name(random.Next(Modules)))}</artifactId></exclusion></exclusions>" : "";
            pom.Append(CultureInfo.InvariantCulture, $"    <dependency><groupId>{Group(other)}</groupId><artifactId>{Name(other)}</artifactId><version>{number}</version><scope>{scope}</scope>{(Chance(10) ? "<optional>true</optional>" : "")}{(Chance(10) ? "<classifier>extra</classifier>" : "")}{exclusion}</dependency>\n");
        }
        pom.Append("  </dependencies>\n</project>\n");
        Write(host, $"{folder}/{file}.pom", Encoding.UTF8.GetBytes(pom.ToString()));
        var jar = Jar($"{host} {name} {version} {stamp}");
        if (!Chance(2))
            Write(host, $"{folder}/{file}.jar", jar);
        if (Chance(80))
            Write(host, $"{folder}/{file}-extra.jar", Jar($"{host} {name} {version} extra {stamp}"));
        if (hasModule)
            Write(host, $"{folder}/{file}.module", Encoding.UTF8.GetBytes(Module(module, version, file, jar, next)));
    }

    private void Parent(string host, string group, string version) =>
        Write(host, $"{group.Replace('.', '/')}/parent/{version}/parent-{version}.pom", Encoding.UTF8.GetBytes(
            $"<project><groupId>{group}</groupId><artifactId>parent</artifactId><version>{version}</version><packaging>pom</packaging><properties><shared.version>{Pick(Versions)}</shared.version></properties></project>"));

    private void Bom(string version)
    {
        var items = Enumerable.Range(0, Modules).Where(_ => Chance(50)).Select(m => $"<dependency><groupId>{Group(m)}</groupId><artifactId>{Name(m)}</artifactId><version>{Pick(Versions)}</version></dependency>").ToArray();
        var text = Encoding.UTF8.GetBytes(
            $"<project><groupId>org.bom</groupId><artifactId>bom</artifactId><version>{version}</version><packaging>pom</packaging><dependencyManagement><dependencies>{string.Concat(items)}</dependencies></dependencyManagement></project>");
        foreach (var host in new[] { "open.lab", "second.lab", "closed.lab", "header.lab" })
            Write(host, $"org/bom/bom/{version}/bom-{version}.pom", text);
    }

    private string Module(int module, string version, string file, byte[] jar, int[] next)
    {
        string Dependencies(bool isApi) => string.Join(",", next.Where((_, i) => !isApi || i % 2 == 0).Select(m =>
            $$"""{"group":"{{Group(m)}}","module":"{{Name(m)}}","version":{{Pick([$$"""{"requires":"{{Pick(Versions)}}"}""", $$"""{"strictly":"{{Pick(Versions)}}"}""", """{"strictly":"[1.0,3.0]","prefers":"2.0"}""", $$"""{"requires":"[1.0,)","rejects":["{{Pick(Versions)}}"]}"""])}}}"""));
        var files = $$"""{"files":[{"name":"{{file}}.jar","url":"{{file}}.jar","size":{{jar.Length}},"sha512":"{{Convert.ToHexStringLower(SHA512.HashData(jar))}}","sha256":"{{Convert.ToHexStringLower(SHA256.HashData(jar))}}","sha1":"{{Convert.ToHexStringLower(SHA1.HashData(jar))}}","md5":"{{Convert.ToHexStringLower(MD5.HashData(jar))}}"}]}"""[1..^1];
        // Общая возможность у соседних модулей: Gradle обязан заметить столкновение.
        var capability = module % 10 < 2 ? $$""","capabilities":[{"group":"{{Group(module)}}","name":"{{Name(module)}}","version":"{{version}}"},{"group":"org.shared","name":"logging{{module / 10}}","version":"1"}]""" : "";
        string Variant(string name, string usage) => $$"""{"name":"{{name}}","attributes":{"org.gradle.category":"library","org.gradle.dependency.bundling":"external","org.gradle.libraryelements":"jar","org.gradle.jvm.version":{{(Chance(3) ? 99 : Pick([8, 11, 17]))}},"org.gradle.usage":"{{usage}}"},"dependencies":[{{Dependencies(usage == "java-api")}}],{{files}}{{capability}}}""";
        return $$"""{"formatVersion":"1.1","component":{"group":"{{Group(module)}}","module":"{{Name(module)}}","version":"{{version}}","attributes":{"org.gradle.status":"release"} },"variants":[{{Variant("apiElements", "java-api")}},{{Variant("runtimeElements", "java-runtime")}}]}""";
    }

    /// <summary>maven-metadata.xml каждого модуля по версиям, которые лежат рядом.</summary>
    private void Lists()
    {
        foreach (var host in Directory.GetDirectories(lab))
            foreach (var folder in Directory.EnumerateDirectories(host, "m*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var versions = Directory.GetDirectories(folder).Select(d => Path.GetFileName(d)!).OrderBy(v => v, StringComparer.Ordinal).ToArray();
                var path = Path.GetRelativePath(host, folder);
                Write(Path.GetFileName(host), $"{path}/maven-metadata.xml", Encoding.UTF8.GetBytes(
                    $"<metadata><groupId>{Path.GetDirectoryName(path)!.Replace('/', '.')}</groupId><artifactId>{Path.GetFileName(path)}</artifactId><versioning><latest>{versions[^1]}</latest><release>{versions[^1]}</release><versions>{string.Concat(versions.Select(v => $"<version>{v}</version>"))}</versions></versioning></metadata>"));
            }
    }

    // Сборка

    /// <summary>Сборка из <paramref name="count"/> проектов: в каждом свой набор репозиториев, зависимостей и правил.</summary>
    public void Build(string folder, int count)
    {
        Host.Delete(folder);
        Directory.CreateDirectory(folder);
        foreach (var host in Hosts[1..5].Where(_ => Chance(50)))
            wide[host] = new(IsInclude: false, Pick(Groups));
        File.WriteAllText(Path.Combine(folder, "settings.gradle"), $"rootProject.name = 'invented'\n{string.Concat(Enumerable.Range(0, count).Select(i => $"include 'p{i}'\n"))}");
        // Проекты по очереди: в отказе сток перечисляет только адреса, которых ещё нет в его кэше, и при параллельных проектах этот список случаен.
        File.WriteAllText(Path.Combine(folder, "gradle.properties"), "org.gradle.parallel=false\n");
        for (var i = 0; i < count; i++)
        {
            var project = Path.Combine(folder, $"p{i}");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "build.gradle"), Script(i));
        }
        // Часть сборок сверяет суммы: у одного файла сумма нарочно чужая, и обе стороны обязаны отказать.
        if (seed % 4 == 3)
            Verification(folder);
    }

    /// <summary>Репозиторий закрывают для группы, которую он раньше отдавал: прежние вопросы о ней туда больше не должны идти.</summary>
    public void Close(string folder)
    {
        var filter = new Filter(IsInclude: false, Groups[0]);
        foreach (var script in Directory.EnumerateFiles(folder, "build.gradle", SearchOption.AllDirectories))
            File.WriteAllText(script, File.ReadAllText(script).Replace("url = 'https://second.lab/';", $"url = 'https://second.lab/'; content {{ {filter.Text} }};", StringComparison.Ordinal));
        foreach (var project in declared)
            for (var i = 0; i < project.Count; i++)
                if (project[i].Host == "second.lab")
                    project[i] = (project[i].Host, [.. project[i].Filters, filter]);
    }

    /// <summary>Пароли больше не подходят: скачанное с прежним паролем не должно достаться.</summary>
    public static void Logout(string folder)
    {
        foreach (var script in Directory.EnumerateFiles(folder, "build.gradle", SearchOption.AllDirectories))
            File.WriteAllText(script, File.ReadAllText(script).Replace("password = 'lab'", "password = 'old'", StringComparison.Ordinal).Replace("value = 'lab'", "value = 'old'", StringComparison.Ordinal));
    }

    private void Verification(string folder)
    {
        var components = Directory.EnumerateFiles(Path.Combine(lab, "open.lab"), "*.jar", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select((file, i) =>
        {
            var parts = Path.GetRelativePath(Path.Combine(lab, "open.lab"), file).Split('/');
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            return $"<component group=\"{string.Join('.', parts[..^3])}\" name=\"{parts[^3]}\" version=\"{parts[^2]}\"><artifact name=\"{parts[^1]}\"><sha256 value=\"{(i % 17 == 0 ? new string('0', 64) : hash)}\"/></artifact></component>";
        });
        Directory.CreateDirectory(Path.Combine(folder, "gradle"));
        File.WriteAllText(Path.Combine(folder, "gradle", "verification-metadata.xml"),
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<verification-metadata xmlns=\"https://schema.gradle.org/dependency-verification\"><configuration><verify-metadata>false</verify-metadata><verify-signatures>false</verify-signatures></configuration><components>{string.Concat(components)}</components></verification-metadata>\n");
    }

    /// <summary>Имена, которых сборка не допускает: ни в одном проекте имя не дошло бы до этого репозитория из-за фильтра или потому, что версия есть в репозитории раньше.</summary>
    /// <param name="usual">Запросы стока: какое имя послал он, то уже не тайна.</param>
    public string[] Leaks(IEnumerable<string> asked, IEnumerable<string> usual)
    {
        static string Name(string address) => address[..address.LastIndexOf('/')];
        var known = usual.Select(Name).ToHashSet();
        return [.. asked.Where(a => !known.Contains(Name(a)) && !IsAllowed(a)).Order(StringComparer.Ordinal)];
    }

    private bool IsAllowed(string address)
    {
        var parts = address.Split('/');
        var isList = parts[^1].StartsWith("maven-metadata.xml", StringComparison.Ordinal) && !parts[^2].EndsWith("-SNAPSHOT", StringComparison.Ordinal);
        var group = string.Join('.', parts[1..(isList ? ^2 : ^3)]);
        var folder = Path.Combine(parts[1..^1]);
        // Недоступный репозиторий останавливает поиск, как и найденная версия.
        bool Stops(string host) => host is "broken.lab" or "closed.lab?" || Directory.Exists(Path.Combine(lab, Real(host), folder));
        return declared.Any(project =>
        {
            foreach (var (host, filters) in project.Where(r => r.Filters.All(f => f.Allows(group))))
            {
                if (Real(host) == parts[0] || host.TrimEnd('?') == parts[0])
                    return true;
                // Списки версий Gradle собирает у всех.
                if (!isList && Stops(host))
                    return false;
            }
            return false;
        });
    }

    /// <summary>Узел, который отвечает: переехавший отсылает к открытому.</summary>
    private static string Real(string host) => host == "moved.lab" ? "open.lab" : host;

    private string Repository(string host)
    {
        Filter[] filters = [.. wide.TryGetValue(host, out var common) ? new[] { common } : [], .. Chance(15) ? new[] { new Filter(Chance(50), Pick(Groups)) } : []];
        declared[^1].Add((host, filters));
        var filter = filters.Length > 0 ? $"content {{ {string.Join("; ", filters.Select(f => f.Text))} }}" : "";
        var login = host switch
        {
            "closed.lab" => Chance(50) ? "credentials { username = 'robot'; password = 'lab' }" : "credentials { username = 'robot'; password = 'lab' }; authentication { basic(BasicAuthentication) }",
            "header.lab" => "credentials(HttpHeaderCredentials) { name = 'Private-Token'; value = 'lab' }; authentication { header(HttpHeaderAuthentication) }",
            _ => "",
        };
        var sources = Chance(10) ? $"metadataSources {{ {Pick(["mavenPom()", "gradleMetadata(); mavenPom()", "mavenPom(); artifact()", "mavenPom(); ignoreGradleMetadataRedirection()"])} }}" : "";
        return $"    maven {{ url = 'https://{host.TrimEnd('?')}/'; {login}; {filter}; {sources} }}\n".Replace("; ;", ";", StringComparison.Ordinal).Replace("; ;", ";", StringComparison.Ordinal);
    }

    private string Version() => random.Next(14) switch { 0 => "1.+", 1 => "[1.0,3.0)", 2 => "latest.release", 3 => "latest.integration", 4 => "+", 5 when Chance(30) => "9.9", 6 when Chance(40) => Newer, _ => Pick(Versions) };

    private string[]? shared;

    private string[] Order() => Hosts.Where(h => h switch { "open.lab" => Chance(96), "broken.lab" or "closed.lab?" => Chance(4), "moved.lab" => Chance(15), _ => Chance(35) }).OrderBy(_ => random.Next()).ToArray();

    private string Script(int number)
    {
        declared.Add([]);
        var text = new StringBuilder("plugins { id 'java-library' }\n\nrepositories {\n");
        // Общий порядок нужен половине серий: когда у каждого проекта он свой, имя где-нибудь да позволено.
        var hosts = seed % 2 == 0 ? shared ??= Order() : Order();
        foreach (var host in hosts.Length == 0 ? ["open.lab"] : hosts)
            text.Append(Repository(host));
        text.Append("}\n\ndependencies {\n");
        if (Chance(35))
            text.Append(CultureInfo.InvariantCulture, $"    implementation {Pick(["platform", "platform", "enforcedPlatform"])}('org.bom:bom:{Pick(["1.0", "2.0"])}')\n");
        foreach (var module in Enumerable.Range(0, 2 + random.Next(5)).Select(_ => random.Next(Modules)).Distinct())
        {
            var notation = $"{Group(module)}:{Name(module)}";
            var conf = Pick(["implementation", "api", "runtimeOnly", "testImplementation"]);
            text.Append(CultureInfo.InvariantCulture, $"    {conf}(");
            text.Append(random.Next(12) switch
            {
                0 => $"'{notation}') {{ version {{ strictly '{Pick(Versions)}' }} }}\n",
                1 => $"'{notation}') {{ version {{ strictly '[1.0,3.0]'; prefer '{Pick(Versions)}' }} }}\n",
                2 => $"'{notation}') {{ version {{ require '[1.0,)'; reject '{Pick(Versions)}' }} }}\n",
                3 => $"'{notation}:{Pick(Versions)}') {{ transitive = false }}\n",
                4 => $"'{notation}:{Pick(Versions)}') {{ exclude group: '{Pick(Groups)}'{(Chance(50) ? $", module: '{Name(random.Next(Modules))}'" : "")} }}\n",
                5 => $"'{notation}:{Pick(Versions)}:extra')\n",
                6 when module < 3 => $"'{notation}:4.0-SNAPSHOT')\n",
                7 when Chance(40) => $"'{notation}')\n",
                _ => $"'{notation}:{Version()}')\n",
            });
        }
        if (Chance(20))
            text.Append(CultureInfo.InvariantCulture, $"    implementation('{Group(0)}:{Name(0)}:4.0-SNAPSHOT')\n");
        if (Chance(40))
            text.Append(CultureInfo.InvariantCulture, $"    constraints {{ implementation('{Group(7)}:{Name(7)}:{Pick(Versions)}'); implementation('{Group(12)}:{Name(12)}') {{ version {{ {Pick(["strictly", "reject", "require"])} '{Pick(Versions)}' }} }} }}\n");
        if (Chance(20))
            text.Append(CultureInfo.InvariantCulture, $"    components {{ all {{ details -> if (details.id.name == '{Name(random.Next(Modules))}') details.allVariants {{ withDependencies {{ {Pick(["clear()", $"add('{Group(5)}:{Name(5)}:1.0')"])} }} }} }} }}\n");
        if (Chance(15) && number > 0)
            text.Append(CultureInfo.InvariantCulture, $"    implementation project(':p{random.Next(number)}')\n");
        text.Append("}\n\nconfigurations.all {\n    resolutionStrategy {\n        cacheDynamicVersionsFor 0, 'seconds'\n        cacheChangingModulesFor 0, 'seconds'\n");
        if (Chance(10))
            text.Append("        failOnVersionConflict()\n");
        if (Chance(20))
            text.Append(CultureInfo.InvariantCulture, $"        force '{Group(9)}:{Name(9)}:{Pick(Versions)}'\n");
        if (Chance(20))
            text.Append(CultureInfo.InvariantCulture, $"        eachDependency {{ if (it.requested.group == '{Pick(Groups)}') it.useVersion('{Pick(Versions)}') }}\n");
        if (Chance(20))
            text.Append(CultureInfo.InvariantCulture, $"        dependencySubstitution {{ substitute module('{Group(11)}:{Name(11)}') using module('{Group(13)}:{Name(13)}:{Pick(Versions)}') }}\n");
        if (Chance(15))
            text.Append(CultureInfo.InvariantCulture, $"        componentSelection {{ all {{ if (it.candidate.version == '{Pick(Versions)}') it.reject('lab') }} }}\n");
        if (Chance(30))
            text.Append("        capabilitiesResolution.all { selectHighestVersion() }\n");
        text.Append("    }\n}\n");
        if (Chance(40))
            text.Append(Delayed(number));
        return text.ToString();
    }

    /// <summary>
    /// Зависимости и исключения, которые появляются только при самом разрешении, как у плагинов: кто прочёл конфигурацию раньше Gradle, получит другой граф.
    /// Так загрузчик молча терял исключения io.spring.dependency-management.
    /// </summary>
    private string Delayed(int number)
    {
        string Create() => $"dependencies.create(\"{Group(4)}:{Name(4)}:${{late}}\")";
        return (number % 4) switch
        {
            // Значение отложенной зависимости меняет withDependencies.
            0 => $"\ndef late = '1.0'\nconfigurations.implementation.dependencies.addLater(provider {{ {Create()} }})\nconfigurations.compileClasspath.withDependencies {{ late = '3.0' }}\n",
            // То же в слушателе beforeResolve самой конфигурации: он зовётся после общих.
            1 => $"\ndef late = '1.0'\nconfigurations.implementation.dependencies.addLater(provider {{ {Create()} }})\nconfigurations.compileClasspath.incoming.beforeResolve {{ late = '3.0' }}\n",
            // Исключения считаются по разрешению копии.
            2 => $"\nconfigurations.runtimeClasspath.withDependencies {{ own ->\n    def copy = configurations.detachedConfiguration(configurations.runtimeClasspath.allDependencies.toArray(new Dependency[0]))\n    copy.incoming.resolutionResult.allComponents {{ if (it.moduleVersion.group == '{Pick(Groups)}') configurations.runtimeClasspath.exclude(group: it.moduleVersion.group, module: it.moduleVersion.name) }}\n}}\n",
            // Версия по умолчанию решается, когда своих зависимостей так и не появилось.
            _ => $"\ndef late = '1.0'\nconfigurations {{ tool }}\nconfigurations.tool.defaultDependencies {{ it.addLater(provider {{ {Create()} }}) }}\nconfigurations.tool.incoming.beforeResolve {{ late = '3.0' }}\n",
        };
    }
}
