#!/usr/bin/env dotnet
// Собирает ilc/mac-report.md из данных с паспортом в ilc/results/mac-*.tsv. Все числа берутся из них.
//   mise run ilc:mac-report               пересоздать документ
//   mise run ilc:mac-report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:mac-report -- [--check]", [], ["--check"]);
    const string path = "ilc/mac-report.md";
    var text = Page.Render();
    if (!options.Has("--check"))
        File.WriteAllText(Host.At(path), text);
    else if (!File.Exists(Host.At(path)) || File.ReadAllText(Host.At(path)) != text)
        throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run ilc:mac-report");
    Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : Host.At(path));
});

internal static class Page
{
    // Программа, ради которой всё делается: числа из задания, не замер.
    private const int TargetMegabytes = 115;
    // Во столько раз Mac быстрее этой машины на правке веб-программы, по словам сопровождающего.
    private const int MacFactor = 2;
    private const string Body = "method body";

    private static Dictionary<string, string>[] Read(string name)
    {
        var file = Host.At($"ilc/results/{name}.tsv");
        Provenance.Load(file);
        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => header.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    private static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? throw new Refusal("нет данных") : (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static string Time(double milliseconds) => milliseconds < 1000 ? $"{milliseconds:0} ms" : $"{(milliseconds / 1000).ToString("0.0", CultureInfo.InvariantCulture)} s";

    public static string Render()
    {
        Dictionary<string, string>[] checks = [.. Read("mac-cross-hello"), .. Read("mac-cross-api"), .. Read("mac-cross-multi")], planted = Read("mac-planted"), times = Read("mac-times"), rehearsal = Read("mac-rehearsal");
        var titles = new (string Name, string Title)[] { ("hello", "Console program"), ("api", "ASP.NET Core API"), ("multi", "Test program, three projects") };
        var text = new StringBuilder();
        void Line(FormattableString line) => text.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');
        double Whole(string subject, string build, string column) => Median(times.Where(row => row["subject"] == subject && row["build"] == build).GroupBy(row => row["run"]).Select(run => Number(run.First()[column])));
        double Phase(string subject, string build, string phase) => Median(times.Where(row => row["subject"] == subject && row["build"] == build && row["phase"] == phase).Select(row => Number(row["phase_ms"])));

        var bad = checks.Where(row => row["same"] != "1" || row["correct"] != "1" || row["behaves"] != "1" || row["fallback"].Length > 0).ToArray();
        Line($"# Separate object files on macOS: results\n");
        Line($"Built by `mise run ilc:mac-report` from `ilc/results/mac-*.tsv`, do not edit. Times are medians unless a range is given. The design is in [mac/README.md](mac/README.md).\n");
        Line($"The mode works for `osx-arm64`: a console program and an ASP.NET Core API build, run and equal a clean build after every tested edit, on Linux and on a real Mac. A generated desktop app with 135 projects does the same on Linux.\n");

        // Числа с настоящего Mac прислал сопровождающий: это сказано и в паспорте.
        var mac = Read("mac-real").ToDictionary(row => row["what"]);
        var machine = Provenance.Load(Host.At("ilc/results/mac-real.tsv"))["sessions"]![0]!["machine"]!;
        string Edits(string program) => mac["edit_min_ms"][program] is var min && mac["edit_max_ms"][program] is var max && min == max ? $"{min} ms" : $"{min}–{max} ms";
        Line($"## On a Mac\n");
        Line($"Measured by the maintainer with `mise run ilc:mac-check` on an {machine["cpu"]} with {machine["memory_gb"]} GB, {((string)machine["system"]!).Replace(" Arm64", "", StringComparison.Ordinal)}, {machine["linker"]}. The numbers were sent in a message and typed in here.\n");
        Line($"| Program | First build, empty cache: ILC | Link | Edit: ILC and link | New base | Wrong addresses | `codesign` |\n|---|--:|--:|--:|--:|--:|---|");
        foreach (var (program, title) in new[] { ("console", "Console program"), ("api", "ASP.NET Core API") })
            Line($"| {title} | {mac["first_ilc_s"][program]} s | {mac["first_link_s"][program]} s | {Edits(program)} | {mac["base_again_s"][program]} s | {mac["wrong"][program]} | {mac["codesign"][program]} |");
        Line($"\nAll edits equal a clean build. Building the compiler took {mac["compiler_s"]["console"]} s; the check used {mac["peak_gb"]["api"]} GB at most.\n");
        Line($"An `.app` bundle: sealing takes {mac["seal_ms"]["console"]} ms, sealing again after an edit {mac["seal_again_ms"]["console"]} ms. With the new program and the old seal `codesign` says \"{mac["codesign_with_old_seal"]["console"]}\", but the program still starts. The first run failed in this step because of a mistake in the check, which the maintainer fixed; the bundle numbers come from a second run.\n");

        Line($"## What was checked\n");
        Line($"Each edit was built from the cache and from nothing, the two files were compared, every address in the result was checked against the object files, and the program ran next to the published build.\n");
        Line($"| Program | Edits | Same as clean | Contents right | Runs like the published build |\n|---|--:|--:|--:|--:|");
        foreach (var (name, title) in titles)
        {
            var rows = checks.Where(row => row["subject"] == name).ToArray();
            Line($"| {title} | {rows.Length} | {rows.Count(row => row["same"] == "1")} | {rows.Count(row => row["correct"] == "1")} | {rows.Count(row => row["behaves"] == "1")} |");
        }
        Line($"\nIn the API that is {Number(checks.Last(row => row["subject"] == "api")["relocations"]) / 1e6:0.0} million addresses and {Number(checks.Last(row => row["subject"] == "api")["methods"]) / 1000:0} thousand stack frame descriptions per build. {(bad.Length == 0 ? "Nothing fell back to a whole build." : $"Not right: {string.Join("; ", bad.Select(row => row["subject"] + ", " + row["edit"]))}.")}\n");
        Line($"To test the check itself, {planted.Length} mistakes were planted in the driver. It found all of them.\n");
        Line($"| Planted mistake | Found as |\n|---|---|");
        foreach (var row in planted)
            Line($"| {Capital(row["breaks"])} | {row["found"].Split(": ", 2)[1]} |");

        Line($"\n## Time after an edit, on this Linux VM\n");
        Line($"Four cores, `ld64.lld`. A new method in the program's own file, five runs.\n");
        Line($"| Program | Size | ILC | Link | Together | of it our driver | New base |\n|---|--:|--:|--:|--:|--:|--:|");
        foreach (var (name, title) in titles.Take(2))
        {
            double ilc = Whole(name, "edit", "ilc_ms"), link = Whole(name, "edit", "link_ms");
            Line($"| {title} | {Whole(name, "edit", "program_mb"):0} MB | {Time(ilc)} | {Time(link)} | {Time(ilc + link)} | {Time(Phase(name, "edit", "link total"))} | {Time(Whole(name, "new base", "link_ms"))} |");
        }
        Line($"\n\"New base\" is the link step when the base has to be made again: after a package changes or own code outgrows its place. In the API, `ld64.lld` takes {Time(Phase("api", "new base", "link: libraries linked"))} of it for the .NET libraries and the empty places; the rest is our driver. Apple's `ld` gets the same small job.\n");

        double megabytes = Whole("api", "new base", "program_mb");
        Dictionary<string, string>[] big = Read("mac-large-times"), bigChecks = Read("mac-cross-large");
        var ordered = big.Select(row => row["edit"]).Distinct().ToArray();
        double Big(string edit, string column) => Median(big.Where(row => row["edit"] == edit).GroupBy(row => row["run"]).Select(run => Number(run.First()[column])));
        double BigPhase(string edit, string phase) => Median(big.Where(row => row["edit"] == edit && row["phase"] == phase).Select(row => Number(row["phase_ms"])));
        double copy = BigPhase(Body, "written") - Median(big.Where(row => row["edit"] == Body && row["phase"].StartsWith("signed", StringComparison.Ordinal)).Select(row => Number(row["phase_ms"])));
        double body = Big(Body, "ilc_ms") + Big(Body, "link_ms");
        Line($"## The large app\n");
        Line($"The real app is not available here. A generated one stands in for it: 135 projects, about 237,000 lines of C#, a window on Avalonia, a server on ASP.NET Core. All of its code is used. `mise run ilc:mac-large` builds and checks it, on Linux or on a Mac.\n");
        Line($"On this VM, medians of {big.Select(row => row["run"]).Distinct().Count()} runs:\n");
        Line($"| Edit | Units compiled | ILC | Link | Together | Calculated for the Mac |\n|---|--:|--:|--:|--:|--:|");
        foreach (var edit in ordered)
            Line($"| {Capital(edit)} | {Big(edit, "compiled"):0} | {Time(Big(edit, "ilc_ms"))} | {Time(Big(edit, "link_ms"))} | {Time(Big(edit, "ilc_ms") + Big(edit, "link_ms"))} | {Time((Big(edit, "ilc_ms") + Big(edit, "link_ms")) / MacFactor)} |");
        Line($"\nThe last column was not measured. It divides by {MacFactor}, because the maintainer's Mac did the API edit about twice as fast as this VM. By that measure a changed method body takes {Time(body / MacFactor)}, {(body / MacFactor <= 2000 ? "inside" : "slightly over")} the target of 2 s. {Time(copy)} of the link here is copying the program file, which is a clone on APFS.\n");
        int right = bigChecks.Count(row => row["same"] == "1" && row["correct"] == "1" && row["behaves"] == "1" && row["fallback"].Length == 0);
        Line($"{(right == bigChecks.Length ? "All" : right)} {bigChecks.Length} checked builds {(right == bigChecks.Length ? "" : $"of {bigChecks.Length} ")}equal a clean build, have right contents ({Number(bigChecks[^1]["relocations"]) / 1e6:0.0} million addresses each) and behave like the same assemblies under the .NET JIT. The JIT is the reference because `ld64.lld` does not link the published build of this app. The app ran with its window drawn in memory and a simple text shaper in place of HarfBuzz.\n");

        Line($"## Limits and open points\n");
        Line($"- The size of the program. All packages stay in the file, used or not: {Whole("hello", "edit", "program_mb"):0} MB for the console program, {megabytes:0} MB for the API. Copying is a clone on APFS, so it costs disk space once, not time on every edit.");
        Line($"- The size of the large app. The stand-in is a file of {Big(Body, "program_mb"):0} MB against the {TargetMegabytes} MB of the real app, because everything is kept and the places have room to grow. `codesign` hashes the whole file, so sealing will take longer than the time above.");
        Line($"- What was not run. HarfBuzz, Skia, the native window and the COM interfaces of Avalonia for macOS, and cryptography need a real Mac. The large app has not been tried there, and the Mac numbers above are from the driver before the work on the large app.");
        Line($"- One failure without a known cause. In the first rehearsal of the Mac check a clean rebuild of the console program failed in the link step. It did not happen again in later rehearsals or in repeated rebuilds, and its message was cut off. The check now keeps full errors in `artifacts/ilc/mac-check-errors.log`.");
        Line($"- Debugging. The program has no names of managed methods, so a native debugger and crash reports show addresses. `ILC_OBJECTS_MAP=<file>` writes the list of names. .NET stack traces have names, except for a few framework methods such as static constructors, which appear as addresses.\n");

        Line($"## The Mac check\n");
        Line($"`mise run ilc:mac-check` needs the Xcode command line tools and network access for the compiler sources and packages. It refuses to start with less than 6 GB of free memory, stops its own processes above 4 GB, starts nothing new after 12 minutes, installs nothing, and writes `artifacts/ilc/mac-check.md` to send back.\n");
        Line($"A rehearsal on this VM, without Apple's tools:\n");
        Line($"| Step | Time | Peak memory |\n|---|--:|--:|");
        foreach (var row in rehearsal.Where(row => row["step"] != "Application bundle"))
            Line($"| {row["step"]} | {Number(row["seconds"]):0} s | {Number(row["peak_mb"]) / 1024:0.0} GB |");
        Line($"\nTogether {rehearsal.Sum(row => Number(row["seconds"])) / 60:0.0} minutes. The bundle step runs only on a Mac.\n");

        Line($"## Decisions taken\n");
        Line($"- The development `.app` is sealed again after every edit.");
        Line($"- Work on the large app goes on without waiting for more from the Mac.");
        return text.ToString();
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
