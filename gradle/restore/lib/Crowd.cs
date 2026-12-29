// Много сборок сразу, убитый демон, испорченное хранилище и работа без сети: файлы и граф обязаны остаться такими же, как у стока.
#:include Engine.cs

using System.Globalization;
using System.Security.Cryptography;

internal static class Crowd
{
    private const int Many = 4;

    /// <summary>Строки таблицы: проверка, число, верно ли.</summary>
    public static (List<string> Table, int Bad) Run(Mirror mirror)
    {
        var subject = Subject.All.First(s => s.Name == "petclinic");
        subject.Fetch();
        var worktrees = Enumerable.Range(0, Many).Select(i => subject.Worktree($"crowd{i}")).ToArray();
        var table = new List<string> { "check\tnumber\tgood" };
        var bad = 0;
        void Add(string check, long number, bool isGood)
        {
            table.Add($"{check}\t{number.ToString(CultureInfo.InvariantCulture)}\t{(isGood ? "yes" : "no")}");
            Console.WriteLine(table[^1]);
            bad += isGood ? 0 : 1;
        }
        var stock = new Runner("stock", null);
        var home = Lab.Home("crowd-stock");
        mirror.Set(0, 0);
        var expected = stock.Run(worktrees[0], isNew: true, version: subject.Gradle, home: home, label: "stock");
        var offline = stock.Run(worktrees[0], isNew: false, version: subject.Gradle, home: home, label: "stock", extra: ["--offline"]);
        if (expected.Count == 0)
            throw new Refusal(expected.Error);

        var state = Lab.Home("crowd-state");
        var ours = new Runner(Engine.Name, "");
        Dump One(int i, bool isNew = true, bool mayFall = false, params string[] extra) => ours.Run(worktrees[i], isNew, isEmpty: false, version: subject.Gradle, home: Lab.Home($"crowd{i}"), label: $"crowd{i}", state: state, extra: extra, mayFall: mayFall);
        int Different(Dump[] dumps) => dumps.Sum(d => expected.Compare(d).Count);

        // Все сразу и с пустого места.
        Engine.Stop(state);
        Host.Delete(state);
        mirror.Set(1000, 20);
        mirror.Loaded();
        var all = Together(Many, i => One(i));
        // На HEAD и GET адрес один: Gradle спрашивает так плагины, а файл всё равно едет один раз.
        var twice = mirror.Loaded().GroupBy(a => a).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        Add($"{Many} worktrees at once, configurations different from stock", Different(all), Different(all) == 0);
        Add($"{Many} worktrees at once, files downloaded more than once", twice.Length, twice.Length == 0);
        foreach (var address in twice.Take(5))
            Console.WriteLine($"  {address}");

        // Демона убивают посреди загрузки, каждый раз позже.
        for (var kill = 1; kill <= 4; kill++)
        {
            Lab.KillDaemons();
            Engine.Stop(state);
            Host.Delete(state);
            // Кому и второй демон не ответил, тот докачивает сам и говорит об этом. Результат обязан быть тем же.
            var builds = Task.Run(() => Together(2, i => One(i, mayFall: true)));
            var killed = 0;
            while (killed < kill && !builds.IsCompleted)
            {
                // Короткая команда sfah — ещё не демон.
                while (Engine.Daemons(state) == 0 && !builds.IsCompleted)
                    Thread.Sleep(20);
                Thread.Sleep(500 * kill);
                killed += Engine.KillAll(state);
            }
            var dumps = builds.GetAwaiter().GetResult();
            // Сборка, которой не ответил и второй демон, третьего не запускает: убить может быть уже некого.
            Console.WriteLine($"демон убит {killed} раз из {kill}");
            Add($"daemon killed up to {kill} times during a build, configurations different from stock", Different(dumps), Different(dumps) == 0 && killed > 0);
            var broken = Broken(state);
            Add($"daemon killed up to {kill} times during a build, wrong files in the store", broken, broken == 0);
        }

        // В готовом файле испорчен байт, длина прежняя.
        Engine.Stop(state);
        var files = Directory.GetFiles(Path.Combine(state, "maven", "files"), "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0).ToArray();
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(file);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(file, bytes);
        }
        Lab.KillDaemons();
        var repaired = One(0);
        Add("every file of the store damaged, configurations different from stock", Different([repaired]), Different([repaired]) == 0);
        var without = One(0, isNew: false, extra: "--offline");
        Add("--offline after that, configurations different from stock", offline.Compare(without).Count, offline.Compare(without).Count == 0);
        Engine.Stop(state);
        Patched(subject, worktrees[0], expected, Add);
        return (table, bad);
    }

    /// <summary>`sfah gradle` берёт зависимости у демона сам. Переменная это выключает.</summary>
    private static void Patched(Subject subject, string worktree, Dump expected, Action<string, long, bool> add)
    {
        Runner.IsPatched = true;
        var home = Lab.Home("crowd-engine");
        var state = Engine.State(home);
        foreach (var (name, isAsked, environment) in new[]
        {
            ("sfah gradle with SFAH_MAVEN=on", true, new (string, string?)[] { ("SFAH_MAVEN", "on") }),
            ("sfah gradle without it", false, [("SFAH_MAVEN", null)]),
        })
        {
            Lab.KillDaemons();
            var dump = new Runner(Engine.Name, "").Run(worktree, isNew: true, version: subject.Gradle, home: home, label: "engine", environment: environment);
            var asked = (long)Engine.Status(home)["asked"]!;
            add($"{name}, configurations different from stock", expected.Compare(dump).Count, expected.Compare(dump).Count == 0);
            add($"{name}, requests to the daemon", asked, asked > 0 == isAsked);
        }
        Runner.IsPatched = false;
        Lab.KillDaemons();
        Engine.Stop(state);
    }

    private static Dump[] Together(int count, Func<int, Dump> run) => Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Factory.StartNew(() => run(i), TaskCreationOptions.LongRunning))).GetAwaiter().GetResult();

    /// <summary>Файлы хранилища, чьё содержимое не то, что обещает имя.</summary>
    private static int Broken(string state) => Directory.GetFiles(Path.Combine(state, "maven", "files"), "*", SearchOption.AllDirectories)
        .Count(f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))) != Path.GetFileName(Path.GetDirectoryName(f)) + Path.GetFileName(f));
}
