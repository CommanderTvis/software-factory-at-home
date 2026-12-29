#!/usr/bin/env dotnet
// Прямой компилятор .NET в машинный код, см. direct/README.md.
//   dotnet run --file direct/build.cs             собрать для замеров в artifacts/direct/bin
//   dotnet run --file direct/build.cs -- dev      быстрая сборка для разработки в artifacts/direct/dev
//   dotnet run --file direct/build.cs -- fetch    только исходники с патчами в artifacts/direct/src
//   dotnet run --file direct/build.cs -- patch    записать коммиты из artifacts/direct/src в direct/patches
//   dotnet run --file direct/build.cs -- profile <имя.ilc.rsp> <список библиотек>   профиль самого компилятора на этой программе в direct/build/profile
#:include lib/Direct.cs

return Host.Script(() =>
{
    switch (args.FirstOrDefault())
    {
        case null:
            Direct.Build(dev: false);
            Console.WriteLine($"готово: {Direct.Tools}");
            break;
        case "dev":
            Direct.Build(dev: true);
            Console.WriteLine($"готово: {Direct.Dev}");
            break;
        case "fetch":
            Direct.Fetch();
            break;
        case "patch":
            Direct.WritePatches();
            break;
        case "profile" when args is [_, var response, var libraries]:
            Direct.Profile(Path.GetFullPath(response), Path.GetFullPath(libraries));
            break;
        default:
            throw new Refusal("нужно: dev, fetch, patch, profile <имя.ilc.rsp> <список библиотек> или ничего");
    }
});
