// Командная строка csc и выдуманный компилятор: его ответ зависит от всего, что прочёл бы для этих входов настоящий.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Against;

internal enum Map { None, Root, Parent, Inside }

internal enum Pdb { None, Portable, Embedded }

/// <param name="Files">Сборка, PDB и документация в том порядке, в котором их называет <see cref="Host"/>.</param>
/// <param name="MentionsRoot">Путь worktree есть в каком-нибудь дереве, своём или от генератора. Так это узнаёт и CompilerHost.</param>
internal sealed record Answer(bool IsGood, string Output, string[] Files, bool MentionsRoot)
{
    public bool Says(Answer other) => IsGood == other.IsGood && Output == other.Output && Files.AsSpan().SequenceEqual(other.Files);

    public string Flat() => string.Join('\u0001', [IsGood.ToString(), Output, .. Files]);

    /// <summary>То же с меткой вместо корня в сообщениях. Файлы ResultCache отдаёт как есть.</summary>
    public string Template(string root) => (this with { Output = Output.Replace(root, "\u0002", StringComparison.Ordinal) }).Flat();
}

/// <summary>Один вопрос компилятору. Пути здесь от папки проекта, а папка проекта — <c>P</c> в корне worktree.</summary>
internal sealed partial record Question
{
    public bool Check { get; init; }
    public int Define { get; init; }
    public Map Map { get; init; }
    public Pdb Pdb { get; init; }
    public string[] Sources { get; init; } = [];
    public string[] References { get; init; } = [];
    public string[] Analyzers { get; init; } = [];
    public string[] Additional { get; init; } = [];
    public string[] Configs { get; init; } = [];
    public string[] Embedded { get; init; } = [];
    public string[] Resources { get; init; } = [];
    public string? RuleSet { get; init; }
    public string? KeyFile { get; init; }
    public string? SourceLink { get; init; }
    public string? Icon { get; init; }
    public string? Manifest { get; init; }
    public string? Win32 { get; init; }
    public string? Documentation { get; init; }
    public string? Library { get; init; }

    public static string Folder(string root) => root + "/P";

    public string[] Args(string root)
    {
        string At(string path) => Path.GetFullPath(path, Folder(root));
        var args = new List<string> { "/target:library", "/deterministic+", $"/define:V{Define}", "/out:" + At("obj/P.dll") };
        args.Add(Pdb switch { Pdb.None => "/debug-", Pdb.Portable => "/debug:portable", _ => "/debug:embedded" });
        if (Pdb == Pdb.Portable)
            args.Add("/pdb:" + At("obj/P.pdb"));
        args.AddRange(Maps(root).Select(map => $"/pathmap:{map.From.TrimEnd('/')}={map.To.TrimEnd('/')}"));
        // Относительная ссылка остаётся относительной: её компилятор ищет сам.
        args.AddRange(References.Select(path => "/reference:" + path));
        if (Library is not null)
            args.Add("/lib:" + At(Library));
        args.AddRange(Analyzers.Select(path => "/analyzer:" + At(path)));
        args.AddRange(Additional.Select(path => "/additionalfile:" + At(path)));
        args.AddRange(Configs.Select(path => "/analyzerconfig:" + At(path)));
        args.AddRange(Embedded.Select(path => "/embed:" + At(path)));
        args.AddRange(Resources.Select(path => $"/resource:{At(path)},P.{Path.GetFileName(path)}"));
        void Add(string name, string? path)
        {
            if (path is not null)
                args.Add($"/{name}:{At(path)}");
        }
        Add("ruleset", RuleSet);
        Add("keyfile", KeyFile);
        Add("sourcelink", SourceLink);
        Add("win32icon", Icon);
        Add("win32manifest", Manifest);
        Add("win32res", Win32);
        Add("doc", Documentation);
        args.AddRange(Sources.Select(At));
        return [.. args];
    }

    /// <summary>Вопрос без места, где он задан. Куда пишется сборка, без PDB на ответ не влияет.</summary>
    public string Name(string root) =>
        (Check ? "check " : "emit ") + string.Join('\n', Args(root).Where(arg => Pdb != Pdb.None || !arg.StartsWith("/out:", StringComparison.Ordinal))).Replace(root, "\u0002");

    private (string From, string To)[] Maps(string root) => Map switch
    {
        Map.None => [],
        Map.Root => [(root + "/", "/_/")],
        Map.Parent => [(Path.GetDirectoryName(root) + "/", "/_/")],
        _ => [(Folder(root) + "/sub/", "/sub/")],
    };

    private sealed class Missing : Exception;

    /// <param name="read">Чтение файла. null: его нет.</param>
    public Answer Run(string root, Func<string, byte[]?> read)
    {
        var (output, assembly, symbols, documentation, generated) = (new StringBuilder(), new StringBuilder(), new StringBuilder(), new StringBuilder(), new StringBuilder());
        var folder = Folder(root);
        var mentions = false;
        string At(string path) => Path.GetFullPath(path, folder);
        byte[] Read(string path) => read(path) ?? throw new Missing();
        string Mapped(string path) => Maps(root) is [var map] && path.StartsWith(map.From, StringComparison.Ordinal) ? map.To + path[map.From.Length..] : path;
        try
        {
            // Наборы правил читает уже разбор командной строки.
            if (RuleSet is not null)
            {
                Read(At(RuleSet));
                Rules(At(RuleSet), []);
            }
            assembly.Append($"define {Define}\nP.dll\n");
            var signed = KeyFile;
            foreach (var path in Sources.Select(At))
                Source(path);
            foreach (var reference in References)
                output.Append($"warning CS1701: {Short(Read(Found(reference, Library is null ? [""] : ["", Library])))}\n");
            if (signed is not null)
                output.Append($"warning CS8002: {Short(Read(Found(signed, ["", "obj"])))}\n");
            foreach (var path in Embedded.Except(Sources).Select(At))
            {
                var content = Read(path);
                if (!Check)
                    symbols.Append($"embedded {Mapped(path)} {Convert.ToBase64String(content)}\n");
            }
            var isCurious = false;
            foreach (var path in Analyzers.Select(At))
            {
                var content = Read(path);
                isCurious |= Text(content).Contains("curious", StringComparison.Ordinal);
                output.Append($"warning AN0: {Short(content)}\n");
            }
            foreach (var path in Configs.Select(At))
            {
                foreach (var line in Text(Read(path)).Split('\n'))
                {
                    if (!line.StartsWith("build_property.projectdir", StringComparison.Ordinal))
                        output.Append($"warning CFG: {line}\n");
                    else if (isCurious)
                        generated.Append($"// {line}\n");
                }
            }
            foreach (var path in Analyzers.Length == 0 ? [] : Additional.Select(At))
            {
                var text = Text(Read(path));
                output.Append($"{path}(1,1): warning AN1: {text.Split('\n')[0]}\n");
                generated.Append($"// {text}\n// {(isCurious ? path : Path.GetFileName(path))}\n");
            }
            mentions |= generated.ToString().Contains(root, StringComparison.Ordinal);
            if (Check)
                return new Answer(true, output.ToString(), [], mentions);

            assembly.Append(generated);
            foreach (var path in Resources)
                assembly.Append($"resource {Path.GetFileName(path)} {Short(Read(At(path)))}\n");
            foreach (var path in new[] { Win32, Icon, Manifest }.OfType<string>())
                assembly.Append($"win32 {Short(Read(At(path)))}\n");
            if (SourceLink is not null)
                symbols.Append($"sourcelink {Text(Read(At(SourceLink)))}\n");
            // Отладочная информация стоит и в самой сборке: целиком или путём к файлу и его хешем.
            if (Pdb == Pdb.Embedded)
                assembly.Append(symbols);
            else if (Pdb == Pdb.Portable)
                assembly.Append($"pdb {Mapped(At("obj/P.pdb"))} {Short(Encoding.UTF8.GetBytes(symbols.ToString()))}\n");
            return new Answer(true, output.ToString(),
                [assembly.ToString(), .. Pdb == Pdb.Portable ? [symbols.ToString()] : Array.Empty<string>(), .. Documentation is null ? [] : new[] { documentation.ToString() }], mentions);

            void Source(string path)
            {
                var content = Read(path);
                var text = Text(content);
                mentions |= text.Contains(root, StringComparison.Ordinal);
                if (!Check)
                    symbols.Append($"document {Mapped(path)} {Short(content)}\n");
                if (!Check && Embedded.Any(one => At(one) == path))
                    symbols.Append($"embedded {Mapped(path)} {Convert.ToBase64String(content)}\n");
                var shown = path;
                var includes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var line in text.Split('\n'))
                {
                    if (Line().Match(line) is { Success: true } named)
                    {
                        shown = Path.GetFullPath(named.Groups[1].Value, Path.GetDirectoryName(path)!);
                        if (!Check)
                            symbols.Append($"document {Mapped(shown)} {(Embedded.Any(one => At(one) == path) && read(shown) is { } inside ? Convert.ToBase64String(inside) : "")}\n");
                    }
                    else if (line.StartsWith("#warning ", StringComparison.Ordinal))
                        output.Append($"{shown}(2,1): warning CS1030: #warning: '{line[9..]}'\n");
                    else if (line.StartsWith("[assembly: System.Reflection.AssemblyKeyFile(\"", StringComparison.Ordinal))
                        signed ??= line.Split('"')[1];
                    else if (line == "// caller")
                        assembly.Append($"caller {Mapped(shown)}\n");
                    else if (Documentation is not null && line.StartsWith("///", StringComparison.Ordinal))
                    {
                        foreach (Match include in Include().Matches(line))
                            Included(include.Groups[1].Value, path, shown, includes);
                    }
                    else if (!line.StartsWith("//", StringComparison.Ordinal))
                        assembly.Append($"{line}\n");
                }
            }

            // Сначала рядом с тем, кто включает, потом в папке проекта.
            void Included(string reference, string from, string shown, HashSet<string> seen)
            {
                foreach (var path in new[] { Path.GetFullPath(reference, Path.GetDirectoryName(from)!), At(reference) })
                {
                    if (seen.Contains(path))
                        return;
                    if (read(path) is not { } content)
                        continue;
                    seen.Add(path);
                    var text = Text(content);
                    documentation.Append($"{text}\n");
                    output.Append($"{shown}(3,1): warning CS1574: {text.Split('>')[0]}\n");
                    foreach (Match include in Include().Matches(text))
                        Included(include.Groups[1].Value, path, shown, seen);
                    return;
                }
                output.Append($"{shown}(3,1): warning CS1589: {reference}\n");
            }

            void Rules(string path, HashSet<string> seen)
            {
                // Включённый набор, которого нет, Roslyn молча пропускает.
                if (!seen.Add(path) || read(path) is not { } content)
                    return;
                var text = Text(content);
                output.Append($"warning RULE: {Rule().Match(text).Groups[1].Value}\n");
                foreach (Match include in RuleInclude().Matches(text))
                    Rules(Path.GetFullPath(include.Groups[1].Value, Path.GetDirectoryName(path)!), seen);
            }

            string Found(string path, string[] folders) =>
                folders.Select(one => Path.GetFullPath(path, At(one))).FirstOrDefault(one => read(one) is not null) ?? throw new Missing();
        }
        catch (Missing)
        {
            return new Answer(false, "error CS0006", [], false);
        }
    }

    private static string Text(byte[] content) => new StreamReader(new MemoryStream(content)).ReadToEnd();

    private static string Short(byte[] content) => Convert.ToHexString(SHA256.HashData(content))[..16];

    [GeneratedRegex("^#line [0-9]+ \"([^\"]+)\"$")]
    private static partial Regex Line();

    [GeneratedRegex("<include file='([^']+)'")]
    private static partial Regex Include();

    [GeneratedRegex("<Include Path=\"([^\"]+)\"")]
    private static partial Regex RuleInclude();

    [GeneratedRegex("Id=\"CS0168\" Action=\"([^\"]+)\"")]
    private static partial Regex Rule();
}
