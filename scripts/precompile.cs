#!/usr/bin/env dotnet
// Переводит воркеры на месте в машинный код: для замеров, где он сравнивается с IL. Сборка и выпуск берут lib/Precompile.cs сами.
//
//   dotnet run --file scripts/precompile.cs -- <папка воркеров> [--rid osx-arm64]
#:include lib/Precompile.cs

if (args is not [var workers, .. var rest] || rest is not ([] or ["--rid", _]))
{
    Console.Error.WriteLine("использование: precompile.cs <папка воркеров> [--rid <платформа>]");
    return 2;
}
return Host.Script(() =>
{
    var target = rest is [_, var platform] ? platform : Precompile.Here;
    foreach (var worker in Directory.GetDirectories(Path.GetFullPath(workers), "roslyn-*").Order(StringComparer.Ordinal))
    {
        // Рядом, а не внутри: имя папки воркера нужно, чтобы узнать версию .NET.
        var output = Path.Combine(Directory.CreateTempSubdirectory("sfah-precompile.").FullName, Path.GetFileName(worker));
        try
        {
            Precompile.Run(worker, output, target);
            Host.Mirror(Host.Files(output).ToDictionary(file => Path.GetRelativePath(output, file)), worker);
        }
        finally
        {
            Host.Delete(Path.GetDirectoryName(output)!);
        }
        Console.WriteLine($"{worker}: машинный код для {target}");
    }
});
