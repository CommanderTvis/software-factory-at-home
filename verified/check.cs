#!/usr/bin/env dotnet
// Все доказательства из verified/ и тесты к ним: mise run verified
//   --only имя      один раздел: reuse, regalloc, translation
//   --mutants       ещё и внести в доказанный код ошибки из mutants.tsv: проверка обязана отвергнуть каждую
//   --against       ещё и сверить работающие QuickEdit.cs и ResultCache.cs с доказанной моделью и работой с нуля: [--cases 1000] [--steps 12] [--seed 1]
// Verus берётся из mise, из PATH или по пути в переменной VERUS.
#:include ../scripts/lib/Probe.cs
#:include ../scripts/lib/Options.cs

using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "[--only имя] [--mutants] [--against [--cases 1000] [--steps 12] [--seed 1]]", ["--only", "--cases", "--steps", "--seed"], ["--mutants", "--against"]);
    var home = Host.At("verified");
    string[] crates = options["--only"] is { } only ? [only] : ["reuse", "regalloc", "translation"];
    var verus = Environment.GetEnvironmentVariable("VERUS") is { Length: > 0 } named ? named : "verus";

    Answer Verify(string library, params string[] more) => Probe.Run(verus, ["--crate-type=lib", library, .. more], directory: Path.GetDirectoryName(library), environment: [("RUSTUP_TOOLCHAIN", null)], seconds: 600);

    // Verus собран одной версией Rust и просит именно её, а ставить не ставит.
    var needed = Regex.Match(Probe.Run(verus, ["--version"], environment: [("RUSTUP_TOOLCHAIN", null)]).Text, @"rustup install ([\w.-]+)");
    if (needed.Success)
        Probe.Run("rustup", ["toolchain", "install", needed.Groups[1].Value, "--profile", "minimal", "--no-self-update"]).Require();

    // Допущения: всё, что Verus принимает на веру, обязано стоять в assumptions.tsv с причиной.
    var allowed = File.ReadLines(Path.Combine(home, "assumptions.tsv")).Where(line => line.Length > 0 && !line.StartsWith('#')).Select(line => line.Split('\t')).ToList();
    var used = new HashSet<string[]>();
    var trusted = new Regex(@"\b(assume|admit)\s*\(|assume_new|external_body|assume_specification|external_fn_specification|external_type_specification|external_trait_specification|\baxiom\b|verifier(::|\()(external|truncate|exec_allows_no_decreases_clause|assume)");
    var unknown = new List<string>();
    foreach (var file in crates.SelectMany(crate => Directory.EnumerateFiles(Path.Combine(home, crate, "src"), "*.rs", SearchOption.AllDirectories)))
    {
        var name = Host.Slashes(Path.GetRelativePath(home, file));
        var number = 0;
        foreach (var line in File.ReadLines(file))
        {
            number++;
            var code = line.Split("//")[0];
            if (!trusted.IsMatch(code))
                continue;
            if (allowed.FirstOrDefault(one => one[0] == name && code.Contains(one[1], StringComparison.Ordinal)) is { } known)
                used.Add(known);
            else
                unknown.Add($"{name}:{number}: {line.Trim()}");
        }
    }
    if (unknown.Count > 0)
        throw new Refusal($"допущения без строки в verified/assumptions.tsv:\n{string.Join('\n', unknown)}");
    if (allowed.FirstOrDefault(one => crates.Any(crate => one[0].StartsWith(crate + "/", StringComparison.Ordinal)) && !used.Contains(one)) is { } stale)
        throw new Refusal($"в verified/assumptions.tsv лишняя строка: {string.Join(' ', stale)}");

    var answers = crates.AsParallel().AsOrdered().Select(crate => (crate, answer: Verify(Path.Combine(home, crate, "src/lib.rs")))).ToArray();
    foreach (var (crate, answer) in answers)
    {
        var text = answer.Require();
        var total = Regex.Match(text, @"verification results:: (\d+) verified, 0 errors");
        // Пустой раздел или выключенная проверка тоже кончаются успехом.
        if (!total.Success || total.Groups[1].Value == "0")
            throw new Refusal($"{crate}: Verus ничего не проверил\n{text}");
        Console.WriteLine($"{crate}: доказано {total.Groups[1].Value}, {answer.Seconds:F1} с");
    }
    Console.WriteLine($"допущений внутри доказательств: {used.Count}");

    // Обычные проверки: порча настоящих записей, сверка определений со средой и процессором.
    foreach (var crate in crates)
        Probe.Run("cargo", ["test", "--release", "--quiet", "--manifest-path", Path.Combine(home, "Cargo.toml"), "-p", "verified-" + crate]).Require();
    Console.WriteLine("тесты прошли");

    if (options.Has("--mutants"))
    {
        var folder = Directory.CreateTempSubdirectory("sfah-mutants-").FullName;
        try
        {
            var planted = crates.Where(crate => File.Exists(Path.Combine(home, crate, "mutants.tsv")))
                .SelectMany(crate => File.ReadLines(Path.Combine(home, crate, "mutants.tsv")).Where(line => line.Length > 0 && !line.StartsWith('#')).Select((line, at) => (crate, at, parts: line.Split('\t')))).ToArray();
            var missed = planted.AsParallel().AsOrdered().WithDegreeOfParallelism(Environment.ProcessorCount).Select(one =>
            {
                var (crate, at, parts) = one;
                var copy = Path.Combine(folder, $"{crate}-{at}");
                Host.Copy(Path.Combine(home, crate, "src"), copy);
                var path = Path.Combine(copy, parts[1]);
                var text = File.ReadAllText(path);
                if (text.Split(parts[2]).Length != 2)
                    throw new Refusal($"{crate}, {parts[0]}: «{parts[2]}» в {parts[1]} должно встречаться один раз");
                File.WriteAllText(path, text.Replace(parts[2], parts[3]));
                // Ошибка разбора ничего не говорит о доказательстве.
                static bool IsRejected(Answer answer) => Regex.IsMatch(answer.Text, @"verification results:: \d+ verified, [1-9]\d* errors");
                // Копии и так проверяются разом. Почти всякую ошибку отвергает уже её модуль, и всё остальное проверять незачем.
                string[] frugal = ["--num-threads", "1", "--multiple-errors", "0"];
                var module = Path.ChangeExtension(parts[1], null).Replace("/", "::", StringComparison.Ordinal);
                if (module is not "lib" && IsRejected(Verify(Path.Combine(copy, "lib.rs"), [.. frugal, "--verify-module", module])))
                    return null;
                var answer = Verify(Path.Combine(copy, "lib.rs"), frugal);
                return IsRejected(answer) ? null : $"{crate}, {parts[0]}: {(answer.Code == 0 ? "ошибка доказана как верная" : answer.Text)}";
            }).OfType<string>().ToArray();
            if (missed.Length > 0)
                throw new Refusal(string.Join('\n', missed));
            Console.WriteLine($"внесено ошибок {planted.Length}, проверка отвергла все");
        }
        finally
        {
            Host.Delete(folder);
        }
    }

    if (options.Has("--against") && crates.Contains("reuse"))
    {
        Host.Run("cargo", ["build", "--release", "--quiet", "--manifest-path", Path.Combine(home, "Cargo.toml"), "-p", "verified-reuse"]);
        var program = Host.At("artifacts/verified/against");
        Probe.Run("dotnet", ["build", .. Host.Frugal, "-nologo", "-v", "q", "-c", "Release", Path.Combine(home, "reuse/against"), "-o", program]).Require();
        var library = Path.Combine(home, "target/release", OperatingSystem.IsWindows() ? "verified_reuse.dll" : OperatingSystem.IsMacOS() ? "libverified_reuse.dylib" : "libverified_reuse.so");
        string[] run = [Path.Combine(program, "against.dll"), "--library", library, "--steps", options["--steps"] ?? "12"];
        Console.WriteLine(Probe.Run("dotnet", [.. run, "--cases", options["--cases"] ?? "1000", "--seed", options["--seed"] ?? "1", "--show"]).Require().TrimEnd());
        // Сверка чего-нибудь стоит, только если находит нарочные ошибки движка.
        foreach (var fault in new[] { "reference", "late", "copy" })
        {
            if (Probe.Run("dotnet", [.. run, "--cases", "100"], environment: [("SFAH_ENGINE_FAULT", fault)]).Code != 1)
                throw new Refusal($"сверка не нашла нарочную ошибку {fault}");
        }
        Console.WriteLine("нарочные ошибки движка reference, late и copy найдены");
        // У переноса к новому worktree переключателя ошибок нет: портится копия исходника.
        var neighbour = File.ReadAllText(Host.At("worker/src/Engine/Neighbour.cs"));
        (string Name, string From, string To)[] planted =
        [
            ("автор назвал место", "Demand(written is null,", "Demand(true,"),
            ("хеш файла, который здесь другой", "Demand(!mentioned.TryGetValue(hash, out var path),", "Demand(!mentioned.TryGetValue(hash, out var path) || path.Length > 0,"),
            ("отличия от соседа", "Differences = [.. edited.Distinct()];", "Differences = [.. edited.Distinct().Skip(1)];"),
        ];
        foreach (var (name, from, to) in planted)
        {
            if (neighbour.Split(from).Length != 2)
                throw new Refusal($"{name}: «{from}» в Neighbour.cs должно встречаться один раз");
            var spoiled = Host.At("artifacts/verified/Neighbour.cs");
            File.WriteAllText(spoiled, neighbour.Replace(from, to));
            Probe.Run("dotnet", ["build", .. Host.Frugal, "-nologo", "-v", "q", "-c", "Release", Path.Combine(home, "reuse/against"), "-o", program + "-spoiled", $"-p:NeighbourSource={spoiled}"]).Require();
            if (Probe.Run("dotnet", [Path.Combine(program + "-spoiled", "against.dll"), "--library", library, "--steps", "1", "--cases", "400"]).Code != 1)
                throw new Refusal($"сверка не нашла нарочную ошибку переноса: {name}");
        }
        Console.WriteLine($"нарочные ошибки переноса между worktree найдены: {planted.Length}");

        // Готовые ответы: настоящий ResultCache.cs и модель из answers.rs.
        program = Host.At("artifacts/verified/answers");
        Probe.Run("dotnet", ["build", .. Host.Frugal, "-nologo", "-v", "q", "-c", "Release", Path.Combine(home, "reuse/against-answers"), "-o", program]).Require();
        run = [Path.Combine(program, "against-answers.dll"), "--library", library, "--steps", options["--steps"] ?? "12"];
        Console.WriteLine(Probe.Run("dotnet", [.. run, "--cases", options["--cases"] ?? "300", "--seed", options["--seed"] ?? "1", "--show"]).Require().TrimEnd());
        string[] faults = ["times", "second", "additional", "stale", "root"];
        foreach (var fault in faults)
        {
            if (Probe.Run("dotnet", [.. run, "--cases", fault == "root" ? "100" : "30", "--fault", fault]).Code != 1)
                throw new Refusal($"сверка готовых ответов не нашла нарочную ошибку {fault}");
        }
        Console.WriteLine($"нарочные ошибки в порядке ключей найдены: {string.Join(", ", faults)}");
    }
});
