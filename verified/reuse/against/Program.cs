// Случайные правки: настоящий QuickEdit против сборки с нуля и против доказанной модели.
//   against --library <libverified_reuse> [--cases 300] [--steps 12] [--seed 1] [--show]
// Каждое второе решение начинается новым worktree рядом с собранным: настоящий Neighbour против доказанного settle.
// Нарочную ошибку движка включает SFAH_ENGINE_FAULT (reference, late, copy): тогда расхождение обязано найтись.
using System.Reflection;
using System.Runtime.InteropServices;
using Sfah.Engine;
using Sfah.Worker;
using Sfah.Worker.Engine;

string Option(string name, string otherwise) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : otherwise;
var library = Path.GetFullPath(Option("--library", ""));
NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (_, _, _) => NativeLibrary.Load(library));
var (cases, steps, first) = (int.Parse(Option("--cases", "300")), int.Parse(Option("--steps", "12")), int.Parse(Option("--seed", "1")));
var isShown = args.Contains("--show");
var (edits, quick, wrong, extra, missing, compiled, modelOnly) = (0, 0, 0, 0, 0, 0, 0);
var (worktrees, taken, missed) = (0, 0, 0);
var gate = new Lock();
var texts = Texts.Compare(first, 20 * cases, isShown, out var replaced);
var refusals = new SortedDictionary<string, int>(StringComparer.Ordinal);
var folder = Directory.CreateTempSubdirectory("sfah-against-").FullName;
try
{
    Parallel.For(first, first + cases, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, Play);
}
finally
{
    Directory.Delete(folder, recursive: true);
}
Console.WriteLine($"решений {cases}, правок {edits}; движок сделал сам {quick} с {compiled} компиляциями, отказался {edits - quick}");
foreach (var (reason, count) in refusals)
    Console.WriteLine($"  {count,6}  {reason}");
Console.WriteLine($"новых worktree {worktrees}: у соседа взято {taken}; шагов, которых требует модель, а движок не выполнил: {missed}");
Console.WriteLine($"модель взялась бы сама там, где движок отказался: {modelOnly}");
Console.WriteLine($"неверных папок {wrong}; компиляций, которых требует модель, а движок не сделал: {missing}; лишних: {extra}");
Console.WriteLine($"замена места в тексте: текстов {20 * cases}, с заменой {replaced}, иначе, чем доказано: {texts}");
return wrong + missing + missed + texts > 0 ? 1 : 0;

void Play(int seed)
{
    var random = new Random(seed);
    var home = Path.Combine(folder, seed.ToString());
    var root = Path.Combine(home, "a");
    var one = new Case(root, new string('a', 40), new Random(seed), seed % 2 == 0);
    var sources = new Dictionary<string, string>();
    var version = 0;
    string Text(string path) => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith("template.txt", StringComparison.Ordinal)
        ? $"pub {random.Next(4)}\nbody {version++}\n" + (random.Next(4) == 0 ? $"include src/doc{random.Next(2)}.xml\n" : "") : $"text {random.Next(5)}\n";
    foreach (var path in one.Sources)
        sources[path] = Text(path);
    // Две одинаковые копии в одно место запись считает живыми, только пока содержимое совпадает.
    foreach (var step in one.Steps.Where(step => step.Kind == Kind.Copy && step.From.Length > 1 && step.To.EndsWith(".txt", StringComparison.Ordinal)))
        sources[step.From[1]] = sources[step.From[0]];
    foreach (var step in one.Steps.Where(step => step.Kind == Kind.Copy && step.From.Any(from => from.EndsWith("prebuilt.dll", StringComparison.Ordinal))))
        sources[step.From.Single(from => from.EndsWith("prebuilt.dll", StringComparison.Ordinal))] = one.FromScratch(sources).Files[Case.Assembly(step.Project)];
    var (record, reads) = Targets(one, sources);
    var known = one.FromScratch(sources).Files;
    if (seed % 2 == 0)
        Settle();
    for (var at = 0; at < steps; at++)
    {
        Interlocked.Increment(ref edits);
        foreach (var path in one.Sources.OrderBy(_ => random.Next()).Take(random.Next(1, 3)))
            File.WriteAllText(one.At(path), sources[path] = Text(path));
        var differences = record.Facts.Compare();
        string[] edited = [.. one.Sources.Where(path => known[path] != sources[path])];
        var (expected, _) = one.FromScratch(sources);
        var disk = new Dictionary<string, string>(known);
        foreach (var path in edited)
            disk[path] = sources[path];
        string[][] noted = [.. reads];
        var repeated = Model.Rebuild(one, disk, noted, edited, random);
        if (repeated is not null && one.Steps.SelectMany(one.WrittenBy).Any(path => disk[path] != expected[path]))
            throw new InvalidOperationException($"решение {seed}, правка {at}: ошиблась сама модель");

        var compiler = new CompilerHost(one);
        var order = new BuildOrder(one.At("all.sln"), root, "", new Dictionary<string, string>());
        var edit = new QuickEdit(compiler, record, order, new Dictionary<string, string>(), new Steps());
        if (edit.Run(differences, CancellationToken.None) is not { } answer)
        {
            var reason = edit.Refusal![(edit.Refusal!.IndexOf(": ", StringComparison.Ordinal) + 2)..];
            lock (gate)
            {
                refusals[reason] = refusals.GetValueOrDefault(reason) + 1;
                modelOnly += repeated is null ? 0 : 1;
            }
            (record, reads) = Targets(one, sources);
            known = one.FromScratch(sources).Files;
            continue;
        }
        Interlocked.Increment(ref quick);
        Interlocked.Add(ref compiled, compiler.Asked.Count);
        if (repeated is not null)
        {
            var asked = compiler.Asked.ToHashSet();
            var wanted = repeated.Where(step => one.Steps[step].Kind == Kind.Compile).Select(step => one.Steps[step].Project).ToHashSet();
            Interlocked.Add(ref missing, wanted.Except(asked).Count());
            Interlocked.Add(ref extra, asked.Except(wanted).Count());
        }
        string[] stale = [.. one.Steps.SelectMany(one.WrittenBy).Distinct().Where(path => one.OnDisk(path) != expected[path])];
        if (stale.Length > 0)
        {
            Interlocked.Increment(ref wrong);
            if (isShown)
                Console.WriteLine($"решение {seed}, правка {at}: изменены {string.Join(", ", edited)}; устарели {string.Join(", ", stale)}; {answer.Work}");
            (record, reads) = Targets(one, sources);
        }
        else
        {
            reads = one.FromScratch(sources).Reads;
        }
        known = expected;
    }
    Directory.Delete(home, recursive: true);

    // Дальше решение живёт в новом worktree.
    void Settle()
    {
        Interlocked.Increment(ref worktrees);
        var two = new Case(Path.Combine(home, random.Next(2) == 0 ? "b" : "a/inside"), random.Next(3) == 0 ? one.Commit : new string('b', 40), new Random(seed), true);
        if (random.Next(4) == 0)
        {
            // Автор написал в исходнике одно из двух мест. Сосед собран уже с этим.
            var path = one.Sources[random.Next(one.Sources.Length)];
            sources[path] += $"if {(random.Next(2) == 0 ? one : two).Root}\n";
            (record, reads) = Targets(one, sources);
            known = one.FromScratch(sources).Files;
        }
        Git(one, two);
        foreach (var path in random.Next(4) == 0 ? [] : one.Sources.OrderBy(_ => random.Next()).Take(random.Next(1, 3)))
            sources[path] = Text(path);
        foreach (var path in one.Sources)
            Write(two.At(path), sources[path]);
        var (expected, wanted) = two.FromScratch(sources);

        // Для модели взято всё, кроме компиляций и хешей того, что здесь другое.
        string Moved(string text) => text.Replace(one.Root, two.Root, StringComparison.Ordinal).Replace(one.Commit, two.Commit, StringComparison.Ordinal);
        string[] edited = [.. one.Sources.Where(path => known[path] != sources[path])];
        var disk = new Dictionary<string, string>(sources);
        foreach (var path in one.Steps.SelectMany(one.WrittenBy))
            disk[path] = Moved(known[path]);
        int[] again = [.. Enumerable.Range(0, one.Steps.Count).Where(step => one.Steps[step].Kind == Kind.Compile || one.Steps[step].Kind == Kind.Digest && Moved(known[one.Steps[step].From[0]]) != known[one.Steps[step].From[0]])];
        foreach (var path in again.SelectMany(step => one.WrittenBy(one.Steps[step])))
            disk[path] = "не взято";
        var needed = Model.Settle(two, disk, [.. reads], edited, again) ?? throw new InvalidOperationException($"решение {seed}: модель отказалась от нового worktree");
        var isAuthored = one.Sources.Any(path => sources[path].Contains("if ", StringComparison.Ordinal) || known[path].Contains("if ", StringComparison.Ordinal));
        if (!isAuthored && one.Steps.SelectMany(one.WrittenBy).Any(path => disk[path] != expected[path]))
            throw new InvalidOperationException($"решение {seed}: в новом worktree ошиблась сама модель");

        (one, root) = (two, two.Root);
        var neighbour = Neighbour.Take(record, root, Path.Combine(home, "mark"), _ => null, _ => null, out var problem);
        var compiler = new CompilerHost(one);
        QuickEdit? edit = null;
        if (neighbour is not null)
        {
            record = neighbour.Record;
            edit = new QuickEdit(compiler, record, new BuildOrder(one.At("all.sln"), root, "", new Dictionary<string, string>()), new Dictionary<string, string>(), new Steps(), neighbour);
            if (edit.Run(neighbour.Differences, CancellationToken.None) is null)
                problem = edit.Refusal;
        }
        if (problem is not null || neighbour is null)
        {
            lock (gate)
            {
                var reason = $"новый worktree: {Reason(problem ?? "сосед не подошёл")}";
                refusals[reason] = refusals.GetValueOrDefault(reason) + 1;
            }
        }
        else
        {
            Interlocked.Increment(ref taken);
            var asked = compiler.Asked.ToHashSet();
            Interlocked.Add(ref missed, needed.Count(step => one.Steps[step].Kind is Kind.Place or Kind.Digest || one.Steps[step].Kind == Kind.Compile && !asked.Contains(one.Steps[step].Project)));
            string[] stale = [.. one.Steps.SelectMany(one.WrittenBy).Distinct().Where(path => one.OnDisk(path) != expected[path])];
            if (stale.Length > 0)
            {
                Interlocked.Increment(ref wrong);
                if (isShown)
                    Console.WriteLine($"решение {seed}, новый worktree: изменены {string.Join(", ", edited)}; неверны {string.Join(", ", stale)}");
            }
            else
            {
                (reads, known) = (wanted, expected);
                return;
            }
        }
        (record, reads) = Targets(one, sources);
        known = expected;
    }
}

// Причина отказа без имён файлов.
static string Reason(string text) => System.Text.RegularExpressions.Regex.Replace(text.Contains(": ", StringComparison.Ordinal) ? text[(text.IndexOf(": ", StringComparison.Ordinal) + 2)..] : text, @"\S*/\S*", "…");

static void Write(string path, string content)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
}

// Данные git ровно в том объёме, в каком их читает GitPlace.
static void Git(Case one, Case two)
{
    var own = Path.Combine(one.Root, ".git/worktrees/b");
    Write(Path.Combine(one.Root, ".git/HEAD"), one.Commit + "\n");
    Write(Path.Combine(own, "HEAD"), two.Commit + "\n");
    Write(Path.Combine(own, "commondir"), "../..\n");
    Write(Path.Combine(two.Root, ".git"), $"gitdir: {own}\n");
}

// Сборка целями: всё с нуля, и запись о ней, как её делает BuildEngine.Describe.
(BuildRecord, string[][]) Targets(Case one, Dictionary<string, string> sources)
{
    var (files, reads) = one.FromScratch(sources);
    foreach (var (path, content) in files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(one.At(path))!);
        File.WriteAllText(one.At(path), content);
    }
    var trace = new Trace();
    foreach (var path in reads.SelectMany(read => read))
        trace.Add(one.At(path), FileUse.None);
    foreach (var path in one.Steps.SelectMany(one.WrittenBy))
        trace.Add(one.At(path), FileUse.Output);
    // Папки SDK у модели нет, как и у Facts.Watch.
    var facts = Facts.Observe(trace, one.Root, "\0", long.MaxValue, null, out _)!;
    string[] Full(IEnumerable<string> paths) => [.. paths.Select(one.At)];
    return (new BuildRecord
    {
        Root = one.Root, Commit = one.Commit, Branch = "HEAD", GitReaders = [], Facts = facts,
        // Программа из командной строки подменена номером проекта. Включённые файлы Describe добавляет так же.
        Compilations = [.. Enumerable.Range(0, one.Projects).Select(project => new Compilation($"{project}.csproj", one.Root, [project.ToString()], true, [.. Full(one.Inputs[project]).Union(new CompilerHost(one).IncludedFiles([project.ToString()], one.Root))],
            Full(one.WrittenBy(one.Steps.Single(step => step.Kind == Kind.Compile && step.Project == project))), one.At(Case.Assembly(project)), one.HasReference[project] ? one.At($"obj/{project}/ref/{project}.dll") : ""))],
        Copies = [.. one.Steps.Where(step => step.Kind == Kind.Copy).SelectMany(step => step.From.Select(from => (one.At(from), one.At(step.To)))).Where(pair => facts.HashOf(pair.Item1) == facts.HashOf(pair.Item2))],
        ReferenceCopies = [.. one.Steps.Where(step => step.Kind == Kind.Reference).Select(step => (one.At(step.From[0]), one.At(step.To)))],
        Readers = one.Steps.Where(step => step.Kind is Kind.Place or Kind.Digest).Select(step => one.At(step.From[0])).Distinct().ToDictionary(path => path, _ => "a task", StringComparer.Ordinal), Uncertain = [], Isolated = [], KnowsBranch = false, Hashes = [], Hiding = [], Steps = [], Imports = [], Projects = [], Messages = [], Said = [],
    }, reads);
}
