// Страница rust/generators.md: другой генератор кода или компоновщик в сборке для разработки. Подключается к rust/report.cs.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

internal sealed class GeneratorData
{
    private readonly Dictionary<string, string>[] rows, passes;

    public Dictionary<string, string>[] Tests { get; }
    public JsonObject Passport { get; }
    public bool Ours { get; }

    public GeneratorData(string results)
    {
        string At(string name) => Path.Combine(results, name);
        // Таблица поверх прототипа готова позже: страница собирается и без неё.
        Ours = File.Exists(Provenance.PathOf(At("backends.ours.tsv")));
        rows = [.. Data.Read(At("backends.tsv")), .. Ours ? Data.Read(At("backends.ours.tsv")) : []];
        passes = Data.Read(At("passes.tsv"));
        Tests = Data.Read(At("backend-tests.tsv"));
        Passport = Provenance.Load(At("backends.tsv"));
    }

    public Spread? Find(string project, string setup, string step, string column = "seconds") =>
        rows.Where(r => r["project"] == project && r["setup"] == setup && r["step"] == step && r[column] != "").Select(r => Data.Number(r, column)).ToArray() is { Length: > 0 } values ? Spread.Of(values) : null;

    public double Get(string project, string setup, string step, string column = "seconds") =>
        (Find(project, setup, step, column) ?? throw new Refusal($"нет данных: {project} {setup} {step} {column}")).Median;

    public string[] Failed(string project, string setup) => [.. rows.Where(r => r["project"] == project && r["setup"] == setup && r["failed"] != "").Select(r => r["failed"]).Distinct()];

    /// <summary>Доля прохода во времени rustc по всем крейтам, внешним тоже.</summary>
    public double Share(string project, string step, string pass)
    {
        double Sum(string name) => passes.Where(r => r["project"] == project && r["step"] == step && r["pass"] == name).Sum(r => Data.Number(r, "seconds"));
        return Sum(pass) / Sum("total");
    }

    public int Runs => rows.Where(r => r["setup"] == "lld").Max(r => int.Parse(r["run"], CultureInfo.InvariantCulture));
}
