#!/usr/bin/env dotnet
// Что из скачанного при пустой папке пакетов вообще нужно: таблица restore/results/bytes.tsv с паспортом.
//
//   mise run restore:bytes                     пять проектов из restore/changes.tsv
//   mise run restore:bytes -- --subject abp    проба, таблица не пишется
//
// Нужное — файлы, на которые указывают project.assets.json (сборки, ресурсы, native, props и targets, contentFiles), всё из папок analyzers, build и tools
// (их читают MSBuild и компилятор по имени папки), всё у пакетов без ссылок на файлы (targeting packs, инструменты) и служебное: nuspec и подпись.
// Размеры — сжатые, как в архиве: столько пришлось бы качать, забирая из архива отдельные файлы запросами Range.
#:property PublishAot=false
#:include lib/Lab.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run restore:bytes -- [--subject имя]... [--sfah программа]", ["--subject", "--sfah"]);
    var program = Path.GetFullPath(options["--sfah"] ?? Host.At("target/release/sfah"));
    var five = File.ReadLines(Host.At("restore/changes.tsv")).Skip(1).Select(l => l.Split('\t')[0]).ToHashSet();
    var subjects = options.All("--subject").Length > 0 ? Subject.Chosen(options) : [.. Subject.All().Where(s => five.Contains(s.Name))];
    using var mirror = new Mirror();
    var rows = new List<string> { "subject\tpackages\tbytes\tused_bytes\tdocs_bytes\tother_framework_bytes\tother_bytes\tbiggest\tbiggest_bytes\tbiggest_used" };
    foreach (var subject in subjects)
    {
        subject.Prepare();
        using var box = new Box($"bytes-{subject.Name}", mirror);
        box.Clear();
        Lab.Forget(subject.Folder);
        box.Engine(program, subject.Folder, subject.Solution).Require();
        var used = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Lab.Outputs(subject.Folder).Keys.Where(f => f.EndsWith("project.assets.json", StringComparison.Ordinal)))
        {
            var assets = JsonNode.Parse(File.ReadAllText(Path.Combine(subject.Folder, file)))!;
            foreach (var (package, entry) in assets["targets"]!.AsObject().SelectMany(t => t.Value!.AsObject()).Where(p => (string?)p.Value!["type"] == "package"))
            {
                if (!used.TryGetValue(package, out var files))
                    used[package] = files = new(StringComparer.OrdinalIgnoreCase);
                foreach (var kind in new[] { "compile", "runtime", "resource", "native", "runtimeTargets", "build", "buildMultiTargeting", "contentFiles", "embed" })
                    foreach (var (path, _) in entry![kind]?.AsObject() ?? [])
                        files.Add(path);
            }
        }
        var parts = Directory.EnumerateFiles(box.Packages, "*.nupkg", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2 }).Select(file => Part.Of(box.Packages, file, used)).ToArray();
        var biggest = parts.MaxBy(p => p.Bytes)!;
        rows.Add(string.Create(CultureInfo.InvariantCulture, $"{subject.Name}\t{parts.Length}\t{parts.Sum(p => p.Bytes)}\t{parts.Sum(p => p.Used)}\t{parts.Sum(p => p.Docs)}\t{parts.Sum(p => p.Other)}\t{parts.Sum(p => p.Rest)}\t{biggest.Name}\t{biggest.Bytes}\t{biggest.Used}"));
        Console.WriteLine(rows[^1]);
        Lab.Forget(subject.Folder);
    }
    if (args.Length > 0)
        return;
    var table = Host.At("restore/results/bytes.tsv");
    File.WriteAllLines(table, rows);
    Provenance.Write([table], "mise run restore:bytes", subjects.Select(s => (s.Name, $"{s.Url} {s.Commit}")), [], [.. Lab.Code, "restore/bytes.cs", "restore/changes.tsv"]);
});

/// <summary>Байты одного архива: нужные, описания кода (xml рядом со сборкой), сборки для других фреймворков и платформ, остальное.</summary>
internal sealed record Part(string Name, long Bytes, long Used, long Docs, long Other, long Rest)
{
    public static Part Of(string packages, string file, Dictionary<string, HashSet<string>> used)
    {
        var name = Path.GetRelativePath(packages, Path.GetDirectoryName(file)!).Replace('\\', '/');
        var files = used.GetValueOrDefault(name);
        // У инструментов, targeting packs и пакетов только со сборками анализа project.assets.json файлов не называет.
        var isWhole = files is null;
        long needed = 0, docs = 0, other = 0, rest = 0;
        using var archive = ZipFile.OpenRead(file);
        foreach (var entry in archive.Entries)
        {
            var path = Uri.UnescapeDataString(entry.FullName);
            var folder = path.Split('/')[0].ToLowerInvariant();
            var isDescription = path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && archive.GetEntry(Path.ChangeExtension(entry.FullName, ".dll")) is not null;
            if (isDescription && folder is ("lib" or "ref"))
                docs += entry.CompressedLength;
            else if (Is())
                needed += entry.CompressedLength;
            else if (folder is "lib" or "ref" or "runtimes")
                other += entry.CompressedLength;
            else
                rest += entry.CompressedLength;

            bool Is() => isWhole || folder is "analyzers" or "build" or "buildtransitive" or "buildmultitargeting" or "tools" or "sdk" || files!.Contains(path)
                || path.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) || path == ".signature.p7s";
        }
        var bytes = new FileInfo(file).Length;
        // Заголовки и оглавление архива: без оглавления отдельный файл не найти.
        var service = bytes - needed - docs - other - rest;
        return new(name, bytes, needed + service, docs, other, rest);
    }
}
