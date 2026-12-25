// Окружение одного сеанса: клон, обёртки в PATH, контрольная группа, переменные среды.
using System.Globalization;
using System.Text.Json.Nodes;

/// <param name="Name">Задача и группа: cs01, cs01-skill.</param>
internal sealed class Sandbox
{
    private static readonly string[] Node = ["node", "npm", "npx", "pnpm", "yarn", "bun", "corepack"];
    private const string CpuRoot = "/sys/fs/cgroup/cpuacct";

    public string Folder { get; }
    public string Clone { get; }
    /// <summary>Обёртки. Лежат не рядом с клоном, чтобы агент не наткнулся на них, осматривая папку.</summary>
    public string Bin { get; }
    public string SfahHome { get; }
    public string Raw { get; }
    public string Cores { get; }
    public string CpuGroup { get; }
    public string MemoryGroup { get; }
    public Dictionary<string, string> Environment { get; } = [];

    public Sandbox(string name, Repo repo, string commit, string cores, long memoryGb, bool sfah)
    {
        Folder = Study.Place(name);
        Clone = Path.Combine(Folder, repo.Folder);
        Raw = Path.Combine(Study.Raw, name);
        Cores = cores;
        var toolchain = Path.Combine("/opt/toolchains", Study.Code(name));
        Bin = Path.Combine(toolchain, "bin");
        SfahHome = Path.Combine(toolchain, "sfah");
        foreach (var old in new[] { Folder, Raw, toolchain })
            if (Directory.Exists(old))
                Directory.Delete(old, true);
        Directory.CreateDirectory(Raw);
        Study.Clone(repo, commit, Clone);

        var memoryRoot = "/sys/fs/cgroup/memory" + File.ReadLines("/proc/self/cgroup").First(l => l.Split(':')[1] == "memory").Split(':', 3)[2];
        CpuGroup = Path.Combine(CpuRoot, "ws-" + Study.Code(name), "tool");
        MemoryGroup = Path.Combine(memoryRoot, "ws-" + Study.Code(name), "tool");
        Directory.CreateDirectory(Path.GetDirectoryName(MemoryGroup)!);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(MemoryGroup)!, "memory.limit_in_bytes"), (memoryGb << 30).ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(MemoryGroup);
        Directory.CreateDirectory(CpuGroup);

        Directory.CreateDirectory(Bin);
        var search = (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Where(p => !p.Contains("rm-guard") && !p.StartsWith(Study.Work)).ToArray();
        var real = new JsonObject();
        foreach (var tool in repo.Language == "C#" ? ["dotnet", "sfah"] : Node)
        {
            var found = tool == "sfah" ? Path.Combine(Study.Dist, "dist/bin/sfah") : search.Select(p => Path.Combine(p, tool)).FirstOrDefault(File.Exists);
            if (found is null || tool == "sfah" && !sfah)
                continue;
            real[tool] = found;
            File.Copy(Path.Combine(Study.Dist, "agents-shim/shim"), Path.Combine(Bin, tool));
        }
        File.WriteAllText(Path.Combine(toolchain, "conf.json"), new JsonObject
        {
            ["log"] = Path.Combine(Raw, "calls.jsonl"), ["cpu"] = CpuGroup, ["memory"] = MemoryGroup, ["repo"] = Clone, ["real"] = real,
        }.ToJsonString());

        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            if (Keep((string)entry.Key))
                Environment[(string)entry.Key] = (string)entry.Value!;
        var dotnet = search.First(p => File.Exists(Path.Combine(p, "dotnet")));
        Environment["PATH"] = string.Join(':', search.Where(p => p != dotnet).Prepend(Bin));
        Environment["DOTNET_ROOT"] = dotnet;
        Environment["NuGetAudit"] = "false";
        Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = Environment["DOTNET_NOLOGO"] = Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
        // Свои сервер компилятора и узлы MSBuild: общие на пользователя записали бы CPU одного сеанса на другой.
        Environment["SharedCompilationId"] = Environment["MSBUILDNODEHANDSHAKESALT"] = Study.Code(name);
        Environment["SFAH_HOME"] = SfahHome;
        if (!sfah)
            Environment.Remove("SFAH_HOME");
    }

    // Переменные этого сеанса исследователя агенту не нужны: чужие ключи, его папки, сила рассуждений и таймауты. Вход в Claude Code не трогается.
    private static bool Keep(string name) => !(name.StartsWith("AWS_ACCESS") || name.StartsWith("AWS_SECRET") || name.StartsWith("CLOUDSDK_AUTH") || name.StartsWith("SFAH_") || name.StartsWith("AGENT_STUDY")
        || name is "GH_TOKEN" or "GITHUB_TOKEN" or "TMPDIR" or "TMP" or "TEMP" or "OLDPWD" or "PWD" or "TRACEPARENT" or "TOOL_OUTER"
            or "CLAUDE_ADDITIONAL_DIRECTORIES" or "CLAUDE_CODE_ADDITIONAL_DIRECTORIES_CLAUDE_MD" or "CLAUDE_EFFORT" or "CLAUDECODE" or "CLAUDE_CODE_CHILD_SESSION"
            or "CLAUDE_CODE_CHILD_NOTES_DIR" or "CLAUDE_CODE_SESSION_ID" or "CLAUDE_PID" or "CLAUDE_AFTER_LAST_COMPACT" or "CLAUDE_CODE_SYNC_SKILLS" or "CLAUDE_CODE_SYNC_PLUGINS"
            or "CLAUDE_PROJECT_DIR" or "CLAUDE_CODE_REMOTE_SESSION_ID" or "CLAUDE_CODE_REMOTE_SDK_URL" or "CLAUDE_CODE_TEE_SDK_STDOUT" or "CLAUDE_CODE_SYNC_SESSION_REFS" or "CLAUDE_CODE_MESSAGING_SOCKET" or "CLAUDE_CODE_MESSAGING_TOKEN"
            or "CLAUDE_CODE_CONTAINER_ID" or "CLAUDE_CODE_DIAGNOSTICS_FILE" or "CLAUDE_CODE_USER_EMAIL" or "CLAUDE_CODE_POST_FOR_SESSION_INGRESS_V2" or "CLAUDE_CODE_WORKER_EPOCH" or "BASH_DEFAULT_TIMEOUT_MS" or "BASH_MAX_TIMEOUT_MS" or "DOCUMENTS_MCP_SCRATCH_ROOT");

    public void Join(int pid)
    {
        foreach (var group in new[] { CpuGroup, MemoryGroup })
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(group)!, "cgroup.procs"), pid.ToString(CultureInfo.InvariantCulture));
    }

    public double Cpu() => long.Parse(File.ReadAllText(Path.Combine(CpuGroup, "cpuacct.usage")), CultureInfo.InvariantCulture) / 1e9;

    public string Tree()
    {
        // Начинать надо с индекса репозитория, как обёртка: в пустой не попали бы файлы, которые отслеживаются, хотя и названы в .gitignore.
        var copy = Path.Combine(Raw, "index");
        if (!File.Exists(copy))
            File.Copy(Path.Combine(Clone, ".git/index"), copy);
        var index = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = copy };
        Shell.Try(Clone, "git", ["add", "-A"], index);
        return Shell.Try(Clone, "git", ["write-tree"], index).Text.Trim();
    }

    /// <summary>Останавливает то, что сеанс оставил: серверы сборки и демоны. Чужих процессов в его группах нет.</summary>
    public void Close()
    {
        foreach (var group in new[] { CpuGroup, Path.GetDirectoryName(CpuGroup)! })
        {
            for (var attempt = 0; attempt < 50 && File.ReadAllLines(Path.Combine(group, "cgroup.procs")) is { Length: > 0 } pids; attempt++)
            {
                foreach (var pid in pids)
                    Shell.Try("/", "kill", ["-9", pid]);
                Thread.Sleep(100);
            }
        }
        foreach (var group in new[] { CpuGroup, Path.GetDirectoryName(CpuGroup)!, MemoryGroup, Path.GetDirectoryName(MemoryGroup)! })
            try { Directory.Delete(group); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
