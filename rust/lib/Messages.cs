// Сравнение сообщений прототипа и стока.

internal static class Messages
{
    /// <summary>Хеш в имени папки единицы зависит от того, какой программой собирают, и с ответом стока совпасть не может.</summary>
    public static string Unnamed(string text) => System.Text.RegularExpressions.Regex.Replace(text, "/build/([^/\\s]+)/[0-9a-f]{16}/", "/build/$1/HASH/");
}
