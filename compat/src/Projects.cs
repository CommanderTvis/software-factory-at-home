using System.Text.RegularExpressions;

/// <summary>Чужие проекты из compat/projects.txt: скачивает, собирает обычным dotnet build и записывает командные строки csc.</summary>
internal static partial class Projects
{
    private sealed record Project(string Sdk, string Name, string Repository, string Commit, string Path);

    private static IEnumerable<Project> All() => File.ReadLines(Host.At("compat/projects.txt")).Where(line => line.Trim() is not "" and not ['#', ..])
        .Select(line => line.Split(' ')).Select(p => new Project(p[0], p[1], p[2], p[3], p[4]));

    /// <summary>Имя, адрес и коммит каждого проекта, для паспорта.</summary>
    public static IEnumerable<(string, string)> Sources() => All().Where(p => p.Repository != "local")
        .Select(p => (p.Sdk == "*" ? p.Name : $"{p.Name} {p.Sdk}", $"https://github.com/{p.Repository}@{p.Commit}"));

    public static void Prepare(string sdk)
    {
        var empty = new List<string>();
        foreach (var project in All().Where(p => p.Sdk == "*" || p.Sdk == sdk))
        {
            var (tree, commands) = (Work.At("projects", sdk, project.Name), Work.At("commands", sdk, project.Name));
            var done = Path.Combine(commands, ".done");
            if (File.Exists(done) && File.ReadAllText(done) == project.ToString())
                continue;
            Host.Delete(tree);
            Host.Delete(commands);
            Directory.CreateDirectory(commands);
            if (project.Repository == "local")
                Host.Copy(Host.At($"compat/{project.Name}"), tree, "bin", "obj");
            else
                Work.Clone(tree, project.Repository, project.Commit);
            Work.PinSdk(tree, sdk);
            // Код возврата не важен: у чужого проекта могут не собраться тесты, а записанные команды всё равно годятся.
            var build = Probe.Run("dotnet",
            [
                "build", project.Path, "-c", "Release", "-m:3", "-v:m", "-tl:off", "-p:UseSharedCompilation=true", "-p:EnableWindowsTargeting=true", "-p:NuGetAudit=false",
                "-p:CheckSdkVulnerabilities=false", $"-p:CustomAfterMicrosoftCommonTargets={Host.At("compat/capture.targets")}", $"-p:SfahCompatCapture={commands}",
            ], tree, [("NBGV_GitEngine", "Disabled"), ("MSBUILDDISABLENODEREUSE", "1"), ("NUGET_PACKAGES", Work.At("packages"))], seconds: 1800);
            File.WriteAllText(Path.Combine(commands, "build.log"), build.Text);
            var recorded = CscCommand.Load(sdk, project.Name);
            Prune(tree, recorded);
            Console.WriteLine($"{sdk} {project.Name}: команд {recorded.Count}{(build.Code == 0 ? "" : $", сборка с ошибками, см. {commands}/build.log")}");
            if (recorded.Count == 0)
                empty.Add(project.Name);
            else
                File.WriteAllText(done, project.ToString());
        }
        if (empty.Count > 0)
            throw new Refusal($"{sdk}: не записано ни одной команды у {string.Join(", ", empty)}");
    }

    /// <summary>Проекты, их пакеты и команды больше не нужны: для SDK это десятки гигабайт.</summary>
    public static void Delete(string sdk)
    {
        Host.Delete(Work.At("projects", sdk));
        Host.Delete(Work.At("commands", sdk));
        Host.Delete(Work.At("packages"));
    }

    [GeneratedRegex("^[/-](reference|r|analyzer|a|link|l|resource|additionalfile|analyzerconfig):(?:[^=/\"]*=)?(.*)$")]
    private static partial Regex Input();

    /// <summary>Освобождает место: из bin удаляется всё, на что не ссылаются команды.</summary>
    private static void Prune(string tree, List<CscCommand> commands)
    {
        var keep = new HashSet<string>();
        foreach (var command in commands)
        {
            foreach (var input in command.Args.Select(arg => Input().Match(arg)).Where(m => m.Success))
            {
                var path = command.FullPath(input.Groups[2].Value.Split(',')[0]);
                // Зависимости анализатора лежат рядом с ним, поэтому нужна вся его папка.
                keep.Add(input.Groups[1].Value is "analyzer" or "a" ? Path.GetDirectoryName(path)! : path);
            }
        }
        foreach (var file in Host.Files(tree).Where(f => f.Contains("/bin/") && !keep.Contains(f) && !keep.Contains(Path.GetDirectoryName(f)!)).ToList())
        {
            if (new FileInfo(file).Length > 20 << 10)
                File.Delete(file);
        }
        Host.Delete(Path.Combine(tree, ".git"));
    }
}
