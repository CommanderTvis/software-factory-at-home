// Сравнение сообщений прототипа и стока.
using System.Text.RegularExpressions;

internal static class Messages
{
    /// <summary>
    /// Хеш в имени папки единицы зависит от того, какой программой собирают, и с ответом стока совпасть не может. Он же входит в имя файла,
    /// куда rustc пишет слишком длинный тип, а число за ним зависит от хеша крейта.
    /// </summary>
    public static string Unnamed(string text) =>
        Regex.Replace(Regex.Replace(text, "/build/([^/\\s]+)/[0-9a-f]{16}/", "/build/$1/HASH/"), @"-[0-9a-f]{16}\.long-type-\d+\.txt", "-HASH.long-type-N.txt");
}
