using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

/// <summary>Одна компиляция решения: проект и аргументы csc, как их назвал MSBuild.</summary>
/// <param name="Folder">Папка проекта относительно корня worktree, с / на конце.</param>
internal sealed record Unit(string Name, string Folder, string[] Args)
{
    private string? Value(string option) =>
        Args.FirstOrDefault(arg => arg.StartsWith(option, StringComparison.OrdinalIgnoreCase)) is { } found ? found[option.Length..].Trim('"') : null;

    /// <summary>Всё, что пишет компилятор, относительно папки проекта: сборка, PDB, ссылочная сборка, документация.</summary>
    public string[] Outputs { get; private init; } = [];

    public string Assembly => Value("/out:")!;

    public string? Reference => Value("/refout:");

    public string[] References => [.. Args.Where(arg => arg.StartsWith("/reference:", StringComparison.Ordinal) || arg.StartsWith("/analyzer:", StringComparison.Ordinal))
        .Select(arg => arg[(arg.IndexOf(':') + 1)..].Trim('"'))];

    /// <summary>Куда MSBuild копирует готовое: оттуда его берут зависимые проекты.</summary>
    public IEnumerable<(string From, string To)> Copies => Reference is { } reference
        ? [(reference, reference.Replace("/refint/", "/ref/", StringComparison.Ordinal)), (Assembly, InBin(Assembly))]
        : [(Assembly, InBin(Assembly))];

    private static string InBin(string path) => path.StartsWith("obj/", StringComparison.Ordinal) ? "bin/" + path[4..] : path;

    public static Unit Read(string root, string file)
    {
        var project = Path.GetDirectoryName(file)![..file.LastIndexOf("/obj/", StringComparison.Ordinal)];
        var unit = new Unit(Path.GetFileName(project), Path.GetRelativePath(root, project) + "/", File.ReadAllLines(file));
        var pdb = unit.Args.Contains("/debug:portable") || unit.Args.Contains("/debug+") && !unit.Args.Contains("/debug:embedded") ? unit.Value("/pdb:") ?? Path.ChangeExtension(unit.Assembly, ".pdb") : null;
        return unit with { Outputs = [.. new[] { unit.Assembly, pdb, unit.Reference, unit.Value("/doc:") }.OfType<string>()] };
    }

    /// <summary>Те же аргументы для другого набора исходников. Файлы из obj и из чужих папок остаются.</summary>
    public string[] For(State state)
    {
        bool IsOwn(string path) => path.EndsWith(".cs", StringComparison.Ordinal) && path[0] != '/' && !path.StartsWith("obj/", StringComparison.Ordinal) && !path.StartsWith("../", StringComparison.Ordinal);
        string[] sources = [.. state.Sources.Where(path => state.Projects.Owner(path) is { } owner && Projects.Folder(owner) == Folder).Select(path => path[Folder.Length..])];
        var embeds = Args.Any(arg => arg.StartsWith("/embed:", StringComparison.Ordinal));
        return [.. Args.Where(arg => !IsOwn(arg) && !(arg.StartsWith("/embed:", StringComparison.Ordinal) && IsOwn(arg[7..].Trim('"')))),
            .. sources, .. embeds ? sources.Select(path => "/embed:" + path) : []];
    }
}

/// <summary>Ответ компилятора: код, строки вывода и записанные файлы.</summary>
internal sealed record Compiled(int ExitCode, string[] Lines, SortedDictionary<string, byte[]> Files)
{
    /// <summary>Чем отличается от ответа стокового csc. Пусто, если ничем.</summary>
    /// <param name="isSolution">Это сборка решения: файлы в ней только от проектов, которые собрались, и ошибка в другом проекте их не портит.</param>
    public string[] Against(Compiled stock, bool isSolution = false)
    {
        var lines = new List<string>();
        if (ExitCode != stock.ExitCode)
            lines.Add($"код: csc {stock.ExitCode}, sfah {ExitCode}");
        lines.AddRange(stock.Lines.Except(Lines).Select(line => "нет строки: " + line));
        lines.AddRange(Lines.Except(stock.Lines).Select(line => "лишняя строка: " + line));
        // После ошибки файлы остаются недописанными и у csc, их никто не читает.
        if (stock.ExitCode != 0 && !isSolution)
            return [.. lines];
        lines.AddRange(stock.Files.Keys.Except(Files.Keys).Select(name => "нет файла: " + name));
        lines.AddRange(Files.Keys.Except(stock.Files.Keys).Select(name => "лишний файл: " + name));
        foreach (var (name, content) in Files)
        {
            if (stock.Files.TryGetValue(name, out var expected) && !content.AsSpan().SequenceEqual(expected))
                lines.Add($"файл {name}: байт {expected.Length} и {content.Length}, первое отличие на {content.AsSpan().CommonPrefixLength(expected)}");
        }
        return [.. lines];
    }
}

/// <summary>Worktree, который собирают и стоковым csc, и через sfah, на одном и том же месте.</summary>
internal sealed partial class BuildTree(string root, Settings settings, Sfah sfah, string shim, string temporary, string[] places)
{
    public string Root => root;

    private readonly string compiler = File.ReadAllText(Path.Combine(shim, "roslyn"));

    /// <summary>То, что подмене csc передаёт MSBuild.</summary>
    private readonly Dictionary<string, string?> environment = new(sfah.Environment) { ["SFAH_SDK_DIR"] = Path.GetFullPath("../..", File.ReadAllText(Path.Combine(shim, "roslyn"))) };

    private readonly string rsp = Path.Combine(temporary, State.Digest([root]));
    private Dictionary<string, string> compiled = [];
    private State? state;

    public Unit[] Units { get; private set; } = [];

    /// <summary>Где сервер стокового csc ответил не так, как стоковый csc без него.</summary>
    public static List<string> Unstable { get; } = [];

    /// <summary>Правка может назвать путь или коммит другого worktree, а они известны только здесь.</summary>
    private string Expand(string text)
    {
        for (var tree = 0; tree < places.Length; tree++)
            text = text.Replace($"{{tree{tree}}}", places[tree], StringComparison.Ordinal);
        return !text.Contains("{commit}", StringComparison.Ordinal) ? text
            : text.Replace("{commit}", Tool.Run("git", places[0], ["rev-parse", "HEAD"]).Output.Trim(), StringComparison.Ordinal);
    }

    private string Shorten(string line) => line.TrimEnd().Replace(root, Outcome.Root, StringComparison.Ordinal);

    public void Write(State next, IReadOnlyDictionary<string, byte[]> binary)
    {
        if (state is null)
            State.Write(root, State.Empty, binary);
        State.Write(root, (state ?? State.Empty).Difference(next).Select(write => KeyValuePair.Create(write.Key, write.Value is null ? null : Expand(write.Value))));
        state = next;
    }

    /// <summary>Настоящий dotnet build с пустого места: сначала стоковый, потом через подмену csc, как после sfah link.</summary>
    /// <param name="partly">
    /// Годится и решение, где собралась только часть проектов: она и сравнивается. Находка быстрого шага держится на одном проекте,
    /// а соседний в том же состоянии может быть с ошибкой.
    /// </param>
    /// <returns>Расхождения или null, если решение не собирается и стоковым csc.</returns>
    public string[]? Build(out int count, out Compiled stock, out Compiled ours, bool partly = false)
    {
        compiled = [];
        ours = stock = Run("-p:SfahDisabled=true", "-p:UseSharedCompilation=false");
        count = Units.Length;
        if (stock.ExitCode != 0 && !(partly && Units.Length > 0))
            return null;
        ours = Run("-p:SfahLinked=true");
        return ours.Against(stock, isSolution: true);

        Compiled Run(params string[] mode)
        {
            foreach (var project in state!.Projects.All)
            {
                Tool.Delete(Path.Combine(root, Projects.Folder(project), "obj"));
                Tool.Delete(Path.Combine(root, Projects.Folder(project), "bin"));
            }
            var (code, output, errors) = Tool.Run("dotnet", root,
                ["build", settings.Target, "-nologo", "-v:q", "-clp:NoSummary", "-nodeReuse:false", "-m:2", $"-p:CustomAfterMicrosoftCommonTargets={Path.Combine(shim, "fuzz.targets")}", .. mode], sfah.Environment, seconds: 600);
            Units = Sort([.. state!.Projects.All.Select(project => Path.Combine(root, Projects.Folder(project), "obj")).Where(Directory.Exists)
                .SelectMany(folder => Directory.GetFiles(folder, "fuzz.args", SearchOption.AllDirectories)).Order(StringComparer.Ordinal).Select(file => Unit.Read(root, file))]);
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var unit in Units)
                Take(unit, files);
            return new Compiled(code, [.. (output + errors).Split('\n').Select(Shorten).Where(line => Diagnostic().IsMatch(line)).Distinct().Order(StringComparer.Ordinal)], files);
        }
    }

    /// <summary>Проекты в порядке зависимостей.</summary>
    private Unit[] Sort(Unit[] units)
    {
        var owners = new Dictionary<string, Unit>(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            foreach (var (_, to) in unit.Copies)
                owners[Path.GetFullPath(to, root + "/" + unit.Folder)] = unit;
        }
        var sorted = new List<Unit>();
        void Visit(Unit unit)
        {
            if (sorted.Contains(unit))
                return;
            foreach (var reference in unit.References)
            {
                if (owners.TryGetValue(reference, out var owner) && owner != unit)
                    Visit(owner);
            }
            sorted.Add(unit);
        }
        foreach (var unit in units)
            Visit(unit);
        return [.. sorted];
    }

    private void Take(Unit unit, SortedDictionary<string, byte[]> files)
    {
        foreach (var output in unit.Outputs)
        {
            if (File.Exists(root + "/" + unit.Folder + output))
                files[unit.Folder + output] = File.ReadAllBytes(root + "/" + unit.Folder + output);
        }
    }

    /// <summary>Вход проекта, каким его видит MSBuild: исходники и собранные зависимости.</summary>
    private string InputsOf(Unit unit) => State.Digest([
        .. unit.For(state!).Where(arg => arg[0] != '/' && !arg.StartsWith("obj/", StringComparison.Ordinal)).Select(path => path + "\0" + state!.Files.GetValueOrDefault(unit.Folder + path)),
        .. unit.References.Where(path => path.StartsWith(root, StringComparison.Ordinal) && File.Exists(path)).Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))]);

    /// <summary>
    /// Компилирует изменившиеся проекты тем же вызовом, каким это делает MSBuild, но без него: так за то же время проверяется
    /// во много раз больше. Сначала стоковый csc, потом sfah на его месте.
    /// </summary>
    /// <param name="cold">Стоковый csc без своего сервера.</param>
    /// <param name="compare">Получает проект и расхождения после каждой компиляции.</param>
    /// <returns>Собралось ли решение.</returns>
    public bool Compile(bool all, bool cold, Action<Unit, string[], Compiled, Compiled> compare)
    {
        foreach (var unit in Units)
        {
            var inputs = InputsOf(unit);
            if (!all && compiled.GetValueOrDefault(unit.Folder) == inputs)
                continue;
            compiled.Remove(unit.Folder);
            var response = $"{rsp}-{unit.Name}.rsp";
            File.WriteAllLines(response, unit.For(state!).Where(arg => arg != "/noconfig").Select(Quote));
            var stock = Stock(unit, response, cold);
            var ours = Call(unit, shim + "/sfah-csc", ["/noconfig", "@" + response], environment);
            var different = ours.Against(stock);
            // Сервер csc — тоже стоковый код, но живёт он долго. Находка должна держаться и без него.
            if (different.Length > 0)
            {
                var again = Stock(unit, response, cold: true);
                // Ответ sfah, с которым согласен хотя бы один запуск стокового csc, верен: значит, сам csc отвечает по-разному.
                if (again.Against(stock) is { Length: > 0 } unstable)
                {
                    lock (Unstable)
                        Unstable.Add($"{unit.Name}: {string.Join("; ", unstable)}");
                }
                different = ours.Against(again).Length == 0 ? [] : [.. different, .. again.Against(stock).Select(line => "csc против самого себя: " + line)];
                stock = again;
            }
            compare(unit, different, stock, ours);
            if (stock.ExitCode != 0)
                return false;
            foreach (var (name, content) in stock.Files)
                File.WriteAllBytes(Path.Combine(root, name), content);
            foreach (var (from, to) in unit.Copies)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(root + "/" + unit.Folder + to)!);
                File.Copy(root + "/" + unit.Folder + from, root + "/" + unit.Folder + to, overwrite: true);
            }
            compiled[unit.Folder] = inputs;
        }
        return true;
    }

    private Compiled Stock(Unit unit, string response, bool cold)
    {
        // Имя канала занято этим прогоном, поэтому сервер не достанется чужим сборкам и сам уйдёт через минуту простоя.
        return Call(unit, "dotnet", ["exec", Path.Combine(compiler, "csc.dll"), .. cold ? Array.Empty<string>() : ["/shared:" + Path.GetFileName(shim) + State.Digest([shim]), "/keepalive:60"], "/noconfig", "@" + response], null);
    }

    private Compiled Call(Unit unit, string program, string[] args, IReadOnlyDictionary<string, string?>? environment)
    {
        foreach (var output in unit.Outputs)
            File.Delete(root + "/" + unit.Folder + output);
        var (code, output1, errors) = Tool.Run(program, root + "/" + unit.Folder, args, environment);
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        Take(unit, files);
        return new Compiled(code, [.. (output1 + errors).Split('\n').Select(Shorten).Where(line => line.Length > 0).Order(StringComparer.Ordinal)], files);
    }

    /// <summary>MSBuild печатает ещё и время сборки.</summary>
    [GeneratedRegex(@"\b(error|warning)( [A-Z]+\d+)? ?:")]
    private static partial Regex Diagnostic();

    private static string Quote(string arg)
    {
        if (!arg.Contains(' ') || arg.Contains('"'))
            return arg;
        var colon = arg[0] == '/' ? arg.IndexOf(':') : -1;
        return colon > 0 && !File.Exists(arg) ? $"{arg[..(colon + 1)]}\"{arg[(colon + 1)..]}\"" : $"\"{arg}\"";
    }

    /// <summary>Готовит подмену csc и цель, которая записывает аргументы каждой компиляции.</summary>
    public static void Install(string folder, string program, string repository, string roslyn)
    {
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(Path.Combine(folder, "sfah-csc"), program);
        File.WriteAllText(Path.Combine(folder, "roslyn"), roslyn);
        File.WriteAllText(Path.Combine(folder, "sfah.targets"), File.ReadAllText(Path.Combine(repository, "src/sfah.targets"))
            .Replace("{directory}", folder, StringComparison.Ordinal).Replace("{shim}", "sfah-csc", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(folder, "fuzz.targets"), """
            <Project>
              <Import Project="sfah.targets" />
              <PropertyGroup>
                <ProvideCommandLineArgs>true</ProvideCommandLineArgs>
              </PropertyGroup>
              <Target Name="FuzzArguments" AfterTargets="CoreCompile">
                <WriteLinesToFile File="$(IntermediateOutputPath)fuzz.args" Lines="@(CscCommandLineArgs)" Overwrite="true" />
              </Target>
            </Project>
            """);
    }
}
