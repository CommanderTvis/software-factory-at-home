// Таблица замера, который идёт часами. Законченная часть попадает в файл целиком и сразу с паспортом, поэтому после перезапуска машины
// ключ --resume измеряет только недостающие. Подключается через #:include.

/// <param name="passport">Записывает паспорт; true — добавить заход к прежним. null — проба, паспорта нет.</param>
internal sealed class Series
{
    private readonly string file;
    private readonly string[] header;
    private readonly Action<bool>? passport;
    private readonly List<string> part = [];
    private readonly string? earlier;

    public Series(string file, string header, bool resume, Action<bool>? passport)
    {
        (this.file, this.header, this.passport) = (file, header.Split('\t'), passport);
        // Без паспорта не закончена ни одна часть, продолжать нечего.
        if (resume && File.Exists(Provenance.PathOf(file)))
        {
            // Отказ, если таблица оборвана или измерена другим кодом: половины не складываются.
            if (Provenance.Outdated(Provenance.Load(file)) is { Length: > 0 } changed)
                throw new Refusal($"{file}: после прошлого захода изменились {string.Join(", ", changed)}, начните заново без --resume");
            earlier = File.ReadAllText(Provenance.PathOf(file));
        }
        else
        {
            File.WriteAllText(file, header + "\n");
            File.Delete(Provenance.PathOf(file));
        }
    }

    /// <summary>Есть ли уже часть с такими значениями столбцов.</summary>
    public bool Has(params (string Column, object Value)[] key) =>
        File.ReadLines(file).Skip(1).Select(line => line.Split('\t')).Any(row => key.All(k => row[Array.IndexOf(header, k.Column)] == $"{k.Value}"));

    public void Add(params object[] values)
    {
        if (values.Length != header.Length)
            throw new InvalidOperationException($"{file}: столбцов {values.Length}, а в шапке {header.Length}");
        part.Add(string.Join('\t', values));
        Console.WriteLine(part[^1]);
    }

    /// <summary>Часть закончена.</summary>
    public void Commit()
    {
        File.AppendAllText(file, string.Concat(part.Select(row => row + "\n")));
        part.Clear();
        if (passport is null)
            return;
        // Один процесс — один заход, сколько бы частей он ни измерил.
        if (earlier is not null)
            File.WriteAllText(Provenance.PathOf(file), earlier);
        passport(earlier is not null);
    }
}
