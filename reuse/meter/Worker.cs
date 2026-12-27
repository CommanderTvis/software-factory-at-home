// Библиотека worker/src/Reuse спрашивает у воркера две постоянные. Измеритель собирает библиотеку без воркера и отвечает за него.
// Значения те же: проверка пошаговой сборки выключена, корень worktree заменяется так же, как в RoslynCompiler.BuiltRoot.
namespace Sfah.Worker
{
    internal static class CompilerHost
    {
        public const bool VerifiesIncremental = false;
    }

    internal static class RoslynCompiler
    {
        public const string BuiltRoot = "/_sfah/";
    }
}
