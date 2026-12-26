#!/usr/bin/env dotnet
// ILC с нашими патчами, см. ilc/README.md.
//   dotnet run --file ilc/build.cs             собрать в artifacts/ilc/bin
//   dotnet run --file ilc/build.cs -- fetch    только исходники с патчами в artifacts/ilc/src
//   dotnet run --file ilc/build.cs -- patch    записать коммиты из artifacts/ilc/src в ilc/patches
#:include lib/Ilc.cs

return Host.Script(() =>
{
    switch (args.FirstOrDefault())
    {
        case null:
            Ilc.Build();
            Console.WriteLine($"готово: {Ilc.Tools}");
            break;
        case "fetch":
            Ilc.Fetch();
            break;
        case "patch":
            Ilc.WritePatches();
            break;
        default:
            throw new Refusal("нужно: fetch, patch или ничего");
    }
});
