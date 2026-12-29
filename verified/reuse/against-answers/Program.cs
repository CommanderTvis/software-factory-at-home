// Случайные правки: настоящий ResultCache против ответа с нуля и против доказанной модели.
//   against-answers --library <libverified_reuse> [--cases 300] [--steps 12] [--seed 1] [--show] [--fault имя]
// С нарочной ошибкой (times, second, additional, stale, root) расхождение обязано найтись.
using System.Reflection;
using System.Runtime.InteropServices;
using Against;

string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : null;
var library = Path.GetFullPath(Option("--library") ?? "");
NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (_, _, _) => NativeLibrary.Load(library));
var (count, steps, first) = (int.Parse(Option("--cases") ?? "300"), int.Parse(Option("--steps") ?? "12"), int.Parse(Option("--seed") ?? "1"));
var fault = Option("--fault");
if (fault is not null && !Host.Faults.Contains(fault))
    throw new ArgumentException($"нарочной ошибки {fault} нет");
var folder = Directory.CreateTempSubdirectory("sfah-answers-").FullName;
var cases = new Case[count];
var wrong = 0;
try
{
    var parallel = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };
    Parallel.For(0, count, parallel, index => cases[index] = new Case(Path.Combine(folder, (first + index).ToString()), first + index, fault));
    for (var round = 0; round < 3; round++)
    {
        // Воркер верит времени файла, только если тот не менялся уже секунду. Поэтому перед каждым кругом сверка ждёт.
        Thread.Sleep(1100);
        Parallel.ForEach(cases, parallel, one =>
        {
            for (var step = 0; step < steps && one.Mistake is null; step++)
                one.Step();
        });
    }
}
finally
{
    Directory.Delete(folder, recursive: true);
}
for (var index = 0; index < count; index++)
{
    if (cases[index].Mistake is not { } mistake)
        continue;
    if (wrong++ < (args.Contains("--all") ? count : 3) && args.Contains("--show"))
        Console.WriteLine($"случай {first + index}: {mistake}\n");
}
Console.WriteLine($"случаев {count}, вопросов {cases.Sum(one => one.Asked)}; готовых ответов {cases.Sum(one => one.Ready)}");
Console.WriteLine($"сравнено с моделью {cases.Sum(one => one.Compared)}; готовый ответ был только у модели: {cases.Sum(one => one.ModelOnly)}");
Console.WriteLine($"случаев с неверным готовым ответом {wrong}");
return wrong > 0 ? 1 : 0;
