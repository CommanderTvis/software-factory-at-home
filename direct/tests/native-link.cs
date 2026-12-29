#!/usr/bin/env dotnet
// Компоновщик собственной части отдельно от ILC: собирает программу из обычных объектных файлов и архивов.
//   dotnet run --file direct/tests/native-link.cs -- <программа> <файл экспорта или -> <аргументы компоновщика…>
#:property AllowUnsafeBlocks=true
#:property Nullable=disable
#:property ImplicitUsings=disable
#:property PublishAot=false
#:include ../compiler/Link/ElfFormat.cs
#:include ../compiler/Link/ElfInput.cs
#:include ../compiler/Link/FastHash.cs
#:include ../compiler/Link/LinkArguments.cs
#:include ../compiler/Link/LinkRefusal.cs
#:include ../compiler/Link/NativeImage.cs
#:include ../compiler/Link/NativeLinker.cs
#:include ../compiler/Link/NativeLinker.Collect.cs
#:include ../compiler/Link/NativeLinker.Relocate.cs
#:include ../compiler/Link/NativeLinker.Layout.cs
#:include ../compiler/Link/ProgramWriter.cs

using System;
using System.IO;
using System.Linq;
using ILCompiler.DirectLink;

try
{
    var timer = new LinkTimer();
    string exports = args[1] == "-" ? null : args[1];
    var arguments = new LinkArguments(args.Skip(2), exports);
    timer.Mark("чтение");
    string[] names = exports == null ? [] : File.ReadAllLines(exports).Select(line => line.Trim()).Where(line => line.EndsWith(';') && !line.Contains('*') && !line.Contains('}')).Select(line => line.TrimEnd(';')).ToArray();
    NativeImage image = NativeLinker.Link(arguments, [], [], names, 0, 1);
    timer.Mark("компоновка");
    // Запись и чтение кеша проверяются тем же путём.
    image = NativeImage.Deserialize(image.Serialize()) ?? throw new LinkRefusal("образ не читается обратно");
    timer.Mark("кеш");
    ProgramWriter.Write(args[0], image, null, 1, true, timer);
    Console.Error.WriteLine(timer);
    return 0;
}
catch (LinkRefusal refusal)
{
    Console.Error.WriteLine($"отказ: {refusal.Message}");
    return 1;
}
