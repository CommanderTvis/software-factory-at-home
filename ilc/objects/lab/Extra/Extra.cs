// Сборка, на которую Core ссылается только после правки. Её инициализатор должен попасть в запуск программы.
using System.Runtime.CompilerServices;

namespace Extra;

public static class Started
{
    public static int Count;

    [ModuleInitializer]
    internal static void Start() => Count++;
}
