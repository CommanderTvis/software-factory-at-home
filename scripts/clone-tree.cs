#!/usr/bin/env dotnet
// Копирует исходники проекта без obj и bin: получается папка, которая для sfah неотличима от нового worktree.
//   dotnet run --file scripts/clone-tree.cs -- откуда куда      то, что было на новом месте, удаляется
#:include lib/Host.cs

return Host.Script(() =>
{
    if (args is not [var from, var to])
        throw new Refusal("нужно: clone-tree ОТКУДА КУДА");
    var (source, target) = (Path.GetFullPath(from), Path.GetFullPath(to));
    if (!Directory.Exists(source))
        throw new Refusal($"нет папки {source}");
    if (!Path.GetRelativePath(source, target).StartsWith("..", StringComparison.Ordinal) || !Path.GetRelativePath(target, source).StartsWith("..", StringComparison.Ordinal))
        throw new Refusal("одна папка внутри другой");
    Host.Delete(target);
    Host.Copy(source, target, "obj", "bin", ".git", "node_modules");
    File.WriteAllText(Path.Combine(target, ".git"), $"gitdir: {Path.Combine(source, ".git")}\n");
});
