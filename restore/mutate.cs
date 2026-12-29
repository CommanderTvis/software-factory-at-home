#!/usr/bin/env dotnet
// Случайные правки: после каждой движок и штатный restore должны записать одно и то же и одинаково закончиться.
//
//   mise run restore:mutate                                 600 правок сгенерированных решений; таблица restore/results/mutations.tsv с паспортом
//   mise run restore:mutate -- --steps 50 --seed 7          проба, таблица не пишется
//   mise run restore:mutate -- --planted                    найдёт ли сверка нарочные ошибки из restore/planted; restore/results/planted.tsv
//
// Решение — от двух до пяти проектов со ссылками на настоящие пакеты и на придуманные, у которых зависимости разных версий не похожи. Правки меняют версии, диапазоны, фреймворки, платформы, ссылки
// и их флаги, центральные версии, источники, привязку пакетов к ним, файлы блокировки. Движок работает как у пользователя: с памятью о прошлых шагах.
#:property PublishAot=false
#:include lib/Lab.cs
#:include lib/Model.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run restore:mutate -- [--steps 600] [--seed 1] [--parallel 4] [--sfah программа] [--planted] [--direct]", ["--steps", "--seed", "--parallel", "--sfah"], ["--planted", "--direct"]);
    int Number(string name, int usual) => int.Parse(options[name] ?? $"{usual}", CultureInfo.InvariantCulture);
    var (steps, seed, parallel) = (Number("--steps", 600), Number("--seed", 1), Number("--parallel", 4));
    var program = Path.GetFullPath(options["--sfah"] ?? Host.At("target/release/sfah"));
    var isTrial = options["--steps"] is not null || options["--seed"] is not null || options["--sfah"] is not null || options.Has("--direct");
    using var mirror = options.Has("--direct") ? null : new Mirror();
    using var box = new Box($"mutate-{seed}", mirror);
    box.Clear();
    var feed = Path.Combine(box.Root, "feed");
    var real = Pool.Read(mirror);
    var versions = real.Concat(Pool.Invent(feed, real)).ToDictionary();
    if (options.Has("--planted"))
    {
        Planted(box, versions, steps, parallel, isTrial);
        return;
    }
    if (!File.Exists(program))
        throw new Refusal($"нет {program}: cargo build --release");
    var results = Walk(box, versions, program, steps, seed, parallel, stopAtFirst: false, isLoud: isTrial);
    foreach (var group in results.GroupBy(r => r.Outcome))
        Console.WriteLine($"{group.Key}: {group.Count()}");
    if (isTrial)
    {
        foreach (var group in results.Where(r => r.Outcome != "equal").GroupBy(r => $"{r.Outcome}: {r.Detail}").OrderByDescending(g => g.Count()))
            Console.WriteLine($"{group.Count(),4}  {group.Key}");
        return;
    }
    var file = Host.At("restore/results/mutations.tsv");
    File.WriteAllLines(file, [Result.Header, .. results.Select(r => r.Row)]);
    Provenance.Write([file], "mise run restore:mutate", [("nuget.org", "package versions as restore/mirror.cs recorded them")], [("steps", $"{steps}"), ("seed", $"{seed}")], [.. Lab.Code, "restore/mutate.cs"]);
});

static List<Result> Walk(Box box, Dictionary<string, string[]> versions, string program, int steps, int seed, int parallel, bool stopAtFirst, bool isLoud = false)
{
    const int Length = 12, Batch = 6;
    var results = new List<Result>();
    var count = (steps + Length - 1) / Length;
    for (var from = 0; from < count && !(stopAtFirst && results.Any(r => r.IsNoticed)); from += Batch)
    {
        // Папка пакетов растёт на гигабайты за каждые сто правок.
        box.Clear(box.Packages);
        results.AddRange(Batched(box, versions, program, (from, Math.Min(from + Batch, count)), Length, seed, parallel, stopAtFirst, isLoud));
    }
    return [.. results.OrderBy(r => r.Step, StringComparer.Ordinal)];
}

static List<Result> Batched(Box box, Dictionary<string, string[]> versions, string program, (int From, int To) range, int length, int seed, int parallel, bool stopAtFirst, bool isLoud)
{
    var results = new List<Result>();
    // Каждое решение живёт двенадцать правок; номер решения задаёт все его случайные числа, поэтому шаг можно повторить отдельно.
    Parallel.For(range.From, range.To, new ParallelOptions { MaxDegreeOfParallelism = parallel }, (at, state) =>
    {
        var random = new Random(seed * 100_000 + at);
        var model = new Model(random, versions, Path.Combine(box.Root, "feed"));
        var folder = Path.Combine(box.Root, $"solution-{seed}-{at}");
        for (var (step, tries) = (0, 0); step < length && tries < 3 * length && !state.IsStopped; step++, tries++)
        {
            var undo = model.Remember();
            var edit = step == 0 ? "new solution" : model.Change();
            model.Write(folder);
            var result = Compare(box, program, folder, at, $"{seed}/{at:D3}/{tries:D2}", edit);
            lock (results)
            {
                results.Add(result);
                if (isLoud)
                    Console.WriteLine($"{DateTime.Now:T}\t{result.Row}");
                if (result.IsNoticed && stopAtFirst)
                    state.Stop();
            }
            // Правку, с которой штатный restore не справился, отменяют, как сделал бы человек; решение, которое не собралось сразу, заменяют.
            if (result.Outcome == "stock fails" && step == 0)
            {
                box.Clear(folder);
                (model, step) = (new Model(random, versions, Path.Combine(box.Root, "feed")), step - 1);
            }
            else if (result.Outcome == "stock fails" && random.Next(3) > 0)
                undo();
            if (result.Outcome == "different")
                break;
        }
        box.Clear(folder, Path.Combine(box.Root, $"http-{at}"));
    });
    return results;
}

static Result Compare(Box box, string program, string folder, int worker, string step, string edit)
{
    var before = Lab.Outputs(folder).Keys.ToDictionary(f => f, f => File.ReadAllBytes(Path.Combine(folder, f)));
    var engine = box.Engine(program, folder, "All.slnx");
    var written = Lab.Outputs(folder);
    var kept = Path.Combine(Lab.Root, "found", step.Replace('/', '-'));
    if (Directory.Exists(kept))
        Directory.Delete(kept, true);
    Host.Copy(folder, Path.Combine(kept, "engine"));
    // Штатный начинает с тех же файлов, что и движок: если граф проекта не изменился, NuGet прежние файлы не трогает.
    foreach (var file in written.Keys.Where(f => !before.ContainsKey(f)))
        File.Delete(Path.Combine(folder, file));
    foreach (var (file, old) in before)
        File.WriteAllBytes(Path.Combine(folder, file), old);
    // У каждого параллельного потока свой кэш HTTP для штатного restore; NUGET_SCRATCH остаётся общим ради блокировок установки пакетов.
    var stock = box.Stock(folder, "All.slnx", environment: [("NUGET_HTTP_CACHE_PATH", Path.Combine(box.Root, $"http-{worker}"))]);
    if (stock.Code < 0 || engine.Code < 0)
        throw new Refusal($"{step}: {stock.Text}{engine.Text}");
    string Codes(string text) => string.Join(' ', System.Text.RegularExpressions.Regex.Matches(text, "error ([A-Z]+[0-9]+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal));
    // Решение и оба ответа остаются для разбора, только если они разошлись.
    Result Different(string detail)
    {
        Host.Copy(folder, Path.Combine(kept, "stock"));
        File.WriteAllText(Path.Combine(kept, "stock.txt"), stock.Text);
        File.WriteAllText(Path.Combine(kept, "engine.txt"), engine.Text);
        return new(step, edit, "different", $"{kept}: {detail}; {engine.Text.Split((char)10).FirstOrDefault(l => l.StartsWith("graph: ", StringComparison.Ordinal))}");
    }
    void Forget() => Directory.Delete(kept, true);
    if (engine.Code == 2)
    {
        // Штатный справился, а движок отказался: это тоже надо разбирать.
        if (stock.Code == 0)
            Host.Copy(folder, Path.Combine(kept, "stock"));
        else
            Forget();
        var reason = engine.Text.Split('\n').First(l => l.StartsWith("sfah: ", StringComparison.Ordinal))["sfah: ".Length..].Trim();
        return new(step, edit, stock.Code == 0 ? "handed over" : "stock fails", $"{Codes(stock.Text)} {reason}".Trim());
    }
    var difference = Difference.Of(Lab.Outputs(folder), written);
    if (engine.Code != stock.Code)
        return Different($"code {engine.Code} instead of {stock.Code} {Codes(stock.Text)}");
    if (difference.IsEqual)
    {
        Forget();
        return new(step, edit, "equal", Codes(stock.Text));
    }
    return Different(string.Join(", ", difference.Different.Concat(difference.OnlyFirst.Select(f => "нет " + f)).Concat(difference.OnlySecond.Select(f => "лишний " + f)).Take(4)));
}

// Каждая ошибка — правка исходников движка. Программа с ней собирается отдельно и проходит те же случайные правки до первого расхождения.
static void Planted(Box box, Dictionary<string, string[]> versions, int steps, int parallel, bool isTrial)
{
    var source = Path.Combine(box.Root, "planted");
    var rows = new List<string>();
    // Программа без ошибок обязана пройти те же правки чисто: иначе каждая ошибка «нашлась» бы на чужом расхождении.
    foreach (var patch in Directory.GetFiles(Host.At("restore/planted"), "*.patch").Order(StringComparer.Ordinal).Prepend(""))
    {
        box.Clear(source);
        Directory.CreateDirectory(source);
        // Из коммита, а не из рабочей папки: проверка идёт долго, и код за это время мог бы измениться.
        var archive = Path.Combine(box.Root, "planted.tar");
        Host.Run("git", ["-C", Host.Root, "archive", "-o", archive, "HEAD", "Cargo.toml", "Cargo.lock", "src", "worker", "roslyn"]);
        System.Formats.Tar.TarFile.ExtractToDirectory(archive, source, overwriteFiles: false);
        if (patch.Length > 0)
            Host.Run("git", ["apply", "--unsafe-paths", "--directory", source, patch], directory: source);
        // Быстрая сборка: важно, что программа решит, а не за сколько.
        Host.Run("cargo", ["build", "--quiet", "--manifest-path", Path.Combine(source, "Cargo.toml"), "--target-dir", Host.At("artifacts/restore-tools/planted"),
            "--release", "--config", "profile.release.lto=false", "--config", "profile.release.codegen-units=16", "--config", "profile.release.opt-level=1"], directory: source);
        box.Clear(box.Home);
        var results = Walk(box, versions, Host.At("artifacts/restore-tools/planted/release/sfah"), steps, 1, parallel, stopAtFirst: true);
        var found = results.FirstOrDefault(r => r.IsNoticed);
        if (patch.Length == 0)
        {
            Console.WriteLine($"без ошибок\t{results.Count}\t{found?.Row}");
            if (found is not null)
                throw new Refusal("движок расходится со штатным и без нарочных ошибок");
            rows.Add($"00-none\tno bug, the control\tno\t{results.Count}\t");
            continue;
        }
        rows.Add($"{Path.GetFileNameWithoutExtension(patch)}\t{File.ReadLines(patch).First()}\t{(found is null ? "no" : "yes")}\t{results.Count}\t{found?.Row.Replace('\t', ' ')}");
        Console.WriteLine(rows[^1]);
    }
    if (isTrial)
        return;
    var file = Host.At("restore/results/planted.tsv");
    File.WriteAllLines(file, ["bug\twhat\tfound\tsteps\twhere", .. rows]);
    Provenance.Write([file], "mise run restore:mutate -- --planted", [], [("steps", $"{steps}")], [.. Lab.Code, "restore/mutate.cs", "restore/planted"]);
}

internal sealed record Result(string Step, string Edit, string Outcome, string Detail)
{
    /// <summary>Верный движок здесь за штатный не прячется, поэтому и такой отказ выдаёт ошибку.</summary>
    public bool IsNoticed => Outcome is "different" or "handed over";

    public const string Header = "step\tedit\toutcome\tdetail";
    public string Row => $"{Step}\t{Edit}\t{Outcome}\t{Detail.Replace('\t', ' ')}";
}
