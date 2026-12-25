namespace Root;

/// <summary>Зовёт <see cref="Api.Measure(string)"/> и не зовёт <see cref="Api.Spare"/>. Сам этот файл тесты не меняют.</summary>
public static class Users
{
    public static int Total() => Api.Measure("text") + Api.Pick("text").Length;
    internal static void Fill(Slot slot) => System.Console.WriteLine(slot.value);
}
