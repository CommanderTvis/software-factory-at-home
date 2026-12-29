// mbx (Mr Boxington) — кеш сборок для многих worktree. Отдельно от остальных способов: его замер — свой ряд данных со своим паспортом,
// и новая версия mbx не требует повторять всё остальное.

internal static class Mbx
{
    /// <summary>С 2.6.0 инкрементальное состояние переходит и в worktree с другим путём.</summary>
    private const string Version = "2.6.0";

    public static readonly string[] Names = ["mbx", "mbx-worktrees"];

    public static void Install() => Host.Run("mise", ["install", $"mr-boxington@{Version}"]);

    public static string Program => Setups.Tool("mr-boxington", Version, "mbx");

    public static Setup? Get(string name) => name switch
    {
        "mbx" => new(name, $"mbx {Version}", Start.Empty, [("MBX_CACHE_DIR", Setups.Cache)], OwnFirst: true, Store: Store.Mbx),
        // Всё, что документация mbx предлагает для нескольких worktree и что по умолчанию выключено.
        "mbx-worktrees" => new(name, $"mbx {Version}, worktree switches on", Start.Empty,
            [("MBX_CACHE_DIR", Setups.Cache), ("MBX_SHARE_WORKSPACE_ROOT", "1"), ("MBX_SHARED_INCREMENTAL", "1"), ("MBX_SHARED_INCREMENTAL_ANY_PATH", "1")], OwnFirst: true, Store: Store.Mbx),
        _ => null,
    };
}
