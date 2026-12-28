// Проверка проверки: в IL программы вносится ошибка, какую мог бы сделать генератор кода, и сверка обязана её заметить.
#:include Bisect.cs

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal static class Planted
{
    /// <summary>Что портится: метод, найденный по имени, и первая подходящая инструкция в нём.</summary>
    private static readonly (string Name, string Method, byte From, byte To)[] s_bugs =
    [
        ("переход по обратному условию", "Branch", 0x2D, 0x2C),
        ("вычитание вместо сложения", "Sum", 0x58, 0x59),
        ("сдвиг со знаком вместо беззнакового", "Shift", 0x64, 0x63),
        ("сравнение меньше вместо меньше без знака", "Below", 0x37, 0x32),
    ];

    public static void Check(Unit[] units, Compiler compiler)
    {
        var unit = units.FirstOrDefault(u => u.Name == "planted") ?? throw new Refusal("нет программы planted");
        foreach (var (name, method, from, to) in s_bugs)
        {
            var file = Store.At($"planted/{method}/app.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, Spoil(File.ReadAllBytes(unit.Program.Main), method, from, to));
            var report = new Checker(compiler, null, false) { Replace = program => program with { Main = file } }.Check(unit);
            if (report.Outcome != Outcome.Built)
                throw new Refusal($"{name}: программа не собралась\n{report.Text}");
            if (report.Different == 0)
                throw new Refusal($"проверка не заметила: {name}");
            Console.WriteLine($"замечено: {name} ({method})\n{report.Failures[0]}");
        }
    }

    private static byte[] Spoil(byte[] image, string method, byte from, byte to)
    {
        using var reader = new PEReader(new MemoryStream(image));
        var metadata = reader.GetMetadataReader();
        var definition = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).First(m => metadata.GetString(m.Name) == method);
        var body = reader.GetMethodBody(definition.RelativeVirtualAddress);
        var section = reader.PEHeaders.SectionHeaders[reader.PEHeaders.GetContainingSectionIndex(definition.RelativeVirtualAddress)];
        var start = definition.RelativeVirtualAddress - section.VirtualAddress + section.PointerToRawData;
        var code = body.GetILBytes()!;
        var offset = start + (image[start] % 4 == 2 ? 1 : 12);
        var at = Array.IndexOf(code, from);
        if (at < 0)
            throw new Refusal($"в {method} нет инструкции {from:x2}: программу planted изменили");
        image[offset + at] = to;
        return image;
    }
}
