using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace Sfah.Publish;

/// <summary>
/// Запускает генераторы и анализаторы проектов так, как их запустил бы компилятор, и записывает, что они дали.
/// <c>dotnet exec --runtimeconfig csc.runtimeconfig.json Sfah.Publish.Front.dll задание.json ответ.json</c>
/// </summary>
internal static class Program
{
    private static int Main(string[] arguments)
    {
        var task = JsonSerializer.Deserialize(File.ReadAllBytes(arguments[0]), Json.Default.FrontTask)!;
        // Roslyn берётся тот же, которым собирал SDK.
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            Path.Combine(task.Compiler, name.Name + ".dll") is var file && File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        try
        {
            File.WriteAllBytes(arguments[1], JsonSerializer.SerializeToUtf8Bytes(Run(task), Json.Default.ListOutcome));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    // Отдельно: Main не должен требовать Roslyn раньше, чем сказано, где он лежит.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<Outcome> Run(FrontTask task) => Front.Run(task);
}
