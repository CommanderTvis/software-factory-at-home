#!/usr/bin/env dotnet
// Открытая замена большой программы на Avalonia: та же форма и величина, что у закрытой. Описание в publish/README.md.
//   dotnet run --file publish/standin.cs [-- <папка>]    по умолчанию artifacts/publish/work/app
#:include lib/Standin.cs
#:include ../scripts/lib/Host.cs

return Host.Script(() =>
{
    var folder = Path.GetFullPath(args.FirstOrDefault() ?? Host.At("artifacts/publish/work/app"));
    Standin.Create(folder);
    Console.WriteLine($"готово: {folder}, {Standin.Describe(folder)}");
});
