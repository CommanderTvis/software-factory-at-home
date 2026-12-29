// Пары «IL и машинный код» от RyuJIT, второй настоящий компилятор для проверки: код читается из памяти процесса.
// dotnet run --file verified/translation/tests/ryujit.cs -- <сборка.dll> <файл>
// Запускать с DOTNET_TieredCompilation=0: иначе код будет без оптимизаций. Метод с вызовом внутри проверка не возьмёт.
#:property PublishAot=false
#:property AllowUnsafeBlocks=true
using System.Reflection;
using System.Runtime.CompilerServices;

unsafe
{
    if (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0")
        throw new InvalidOperationException("DOTNET_TieredCompilation=0 is required");
    using var file = new StreamWriter(args[1]);
    // Через файл памяти: чтение за край отображения вернёт меньше байтов, а не уронит процесс.
    using var memory = new FileStream("/proc/self/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0);
    var buffer = new byte[4096];
    var written = 0;
    foreach (var method in Assembly.LoadFrom(Path.GetFullPath(args[0])).GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)))
    {
        if (method.GetMethodBody() is not { } body || method.IsGenericMethod)
            continue;
        string[] types = [.. method.GetParameters().Select(p => Name(p.ParameterType))];
        if (types.Contains("?"))
            continue;
        RuntimeHelpers.PrepareMethod(method.MethodHandle);
        var code = (byte*)method.MethodHandle.GetFunctionPointer();
        // Заготовка: jmp [rip + смещение] или jmp на сам код.
        for (var hop = 0; hop < 4; hop++)
        {
            if (code[0] == 0xff && code[1] == 0x25)
                code = *(byte**)(code + 6 + *(int*)(code + 2));
            else if (code[0] == 0xe9)
                code += 5 + *(int*)(code + 1);
            else
                break;
        }
        // Длины здесь не узнать, а проверка идёт только по достижимым инструкциям.
        memory.Position = (long)code;
        var length = 0;
        try
        {
            for (int got; length < buffer.Length && (got = memory.Read(buffer, length, buffer.Length - length)) > 0;)
                length += got;
        }
        catch (IOException) when (length > 0) { }
        var bytes = buffer.AsSpan(0, length);
        file.WriteLine(string.Join('|', string.Join(',', types), body.ExceptionHandlingClauses.Count > 0 ? "?" : string.Join(',', body.LocalVariables.Select(v => Name(v.LocalType))), body.InitLocals ? "1" : "0",
            method.ReturnType == typeof(void) ? "-" : Name(method.ReturnType), Convert.ToHexStringLower(body.GetILAsByteArray()!), Convert.ToHexStringLower(bytes), "", $"{method.DeclaringType}.{method.Name}"));
        written++;
    }
    Console.WriteLine($"{written} methods");
}

static string Name(Type type) => Type.GetTypeCode(type) switch
{
    TypeCode.Boolean or TypeCode.Byte => "U1", TypeCode.SByte => "I1", TypeCode.Int16 => "I2", TypeCode.UInt16 or TypeCode.Char => "U2",
    TypeCode.Int32 or TypeCode.UInt32 => "I4", TypeCode.Int64 or TypeCode.UInt64 => "I8", _ => "?",
};
