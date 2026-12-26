using Kit;

namespace Use;

public class Tasks
{
    public static async Task<int> Run()
    {
        local15();
        var text = await new Work();
        await foreach (var item in new Feed())
            text += item;
        await using var scope = new AsyncScope();
        return text.Length;
    }

    public static void Open()
    {
        using var scope = new Scope();
        using var guard = new Guard();
        Scope.Opened++;
    }
}
