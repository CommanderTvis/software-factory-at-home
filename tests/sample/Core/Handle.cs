namespace Core;

/// <summary>Поле tag только записывается, причём из async-метода: csc о нём молчит, и проверка тоже должна молчать.</summary>
public sealed class Handle
{
    private string name = "", tag = "";

    public string Name => name;

    public static async Task<Handle> OpenAsync(string name, string tag)
    {
        await Task.Yield();
        return new Handle { name = name, tag = tag };
    }
}
