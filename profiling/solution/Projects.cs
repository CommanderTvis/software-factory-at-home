// Решения, на которых идёт замер. Файл и правки каждого выбраны до первого запуска и после результатов не меняются:
// правка внутри метода проекта, от которого зависят другие.

/// <summary>Решение чужого репозитория на закреплённом коммите.</summary>
/// <param name="Sdk">SDK, который выбирает global.json решения.</param>
/// <param name="Difference">Чем второе дерево отличается от первого.</param>
/// <param name="Again">Правка перед повторной командой: первого агента и второго.</param>
internal sealed record Project(string Name, string Url, string Commit, string Solution, string Sdk, Edit Difference, Edit[] Again)
{
    public string File => Difference.File;

    public static readonly Project[] All =
    [
        // Сервер: магазин на ASP.NET Core с базой данных. От Nop.Services зависят сайт и все плагины.
        Make("nopcommerce", "https://github.com/nopSolutions/nopCommerce", "3df67943621acec9ce23a6067a0e720c698cc566", "src/NopCommerce.sln", "11.0.100",
            "src/Libraries/Nop.Services/Catalog/ProductService.cs", "    ",
            ("public virtual async Task DeleteProductAsync(Product product)", "product"),
            ("public virtual async Task UpdateProductAsync(Product product)", "product"),
            ("public virtual async Task UpdateProductsAsync(IList<Product> products)", "products")),
        // Игра. От osu.Game зависят все режимы, программа и тесты. Сборки для телефонов в osu.Desktop.slnf не входят.
        Make("osu", "https://github.com/ppy/osu", "fbbb469a0f91864804a1bd2b1f39a03b020a8add", "osu.Desktop.slnf", "10.0.404",
            "osu.Game/Beatmaps/BeatmapManager.cs", "        ",
            ("public bool Hide(BeatmapInfo beatmapInfo)", "beatmapInfo"),
            ("public virtual WorkingBeatmap CopyExistingDifficulty(BeatmapSetInfo targetBeatmapSet, WorkingBeatmap referenceWorkingBeatmap)", "targetBeatmapSet"),
            ("public void DeleteDifficultyImmediately(BeatmapInfo beatmapInfo)", "beatmapInfo")),
        // Программа с окнами на Avalonia: кошелёк. От WalletWasabi зависят интерфейс, служба и тесты.
        Make("wasabi", "https://github.com/WalletWasabi/WalletWasabi", "b7840895ef1e001dacbba9f8adf5b21cbf12b7b7", "WalletWasabi.slnx", "11.0.100",
            "WalletWasabi/Wallets/WalletManager.cs", "\t",
            ("public void RenameWallet(Wallet wallet, string newWalletName)", "wallet"),
            ("public async Task<Wallet> StartWalletAsync(Wallet wallet)", "wallet"),
            ("public Wallet GetWalletByName(string walletName)", "walletName")),
    ];

    public static Project Find(string name) => All.FirstOrDefault(p => p.Name == name) ?? throw new Refusal($"нет проекта {name}, есть {string.Join(", ", All.Select(p => p.Name))}");

    /// <summary>Одна строка в начале метода: проверка аргумента на null.</summary>
    private static Project Make(string name, string url, string commit, string solution, string sdk, string file, string indent, params (string Method, string Argument)[] edits)
    {
        Edit[] made = [.. edits.Select(e => $"{indent}{e.Method}\n{indent}{{\n" is var before
            ? new Edit(file, before, $"{before}{indent}{(indent == "\t" ? "\t" : "    ")}ArgumentNullException.ThrowIfNull({e.Argument});\n") : null!)];
        return new Project(name, url, commit, solution, sdk, made[0], made[1..]);
    }
}
