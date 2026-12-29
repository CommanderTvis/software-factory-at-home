// Доказанная модель из verified/reuse, вызванная как библиотека: Answers из answers.rs.
using System.Runtime.InteropServices;

namespace Against;

internal sealed unsafe partial class Model : IDisposable
{
    private const string Library = "verified_reuse";

    private readonly nint _answers = sfah_answers_new();

    /// <param name="key">Файл, номер содержимого, время — и так о каждом.</param>
    public ulong? Find(ulong question, ulong[] key)
    {
        ulong answer;
        fixed (ulong* words = key)
            return sfah_answers_find(_answers, question, words, (nuint)key.Length / 3, &answer) == 1 ? answer : null;
    }

    /// <summary>Весь вопрос доказанным порядком. Готового ответа у модели нет, это уже известно.</summary>
    /// <returns>Записала ли она ответ.</returns>
    public bool Ask(ulong question, ulong[] before, ulong[] after, ulong answer)
    {
        fixed (ulong* first = before, second = after)
        {
            return sfah_answers_ask(_answers, question, first, (nuint)before.Length / 3, second, (nuint)after.Length / 3, &answer) switch
            {
                1 => true,
                2 => false,
                _ => throw new InvalidOperationException("модель нашла ответ, которого у неё не было"),
            };
        }
    }

    public void Dispose() => sfah_answers_free(_answers);

    [LibraryImport(Library)]
    private static partial nint sfah_answers_new();

    [LibraryImport(Library)]
    private static partial int sfah_answers_find(nint answers, ulong question, ulong* words, nuint count, ulong* answer);

    [LibraryImport(Library)]
    private static partial int sfah_answers_ask(nint answers, ulong question, ulong* before, nuint beforeCount, ulong* after, nuint afterCount, ulong* answer);

    [LibraryImport(Library)]
    private static partial void sfah_answers_free(nint answers);
}
