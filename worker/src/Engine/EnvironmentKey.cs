using System.Security.Cryptography;
using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>Окружение как вход сборки: проекты видят его переменные как свойства, а программы из задач — напрямую.</summary>
internal static class EnvironmentKey
{
    /// <summary>
    /// Меняются от вызова к вызову и от окна к окну, а на результат сборки почти никогда не влияют. Проекты, которые всё же называют одну из них,
    /// находит <see cref="Variables"/>, и для них она входит в ключ.
    /// </summary>
    private static readonly HashSet<string> Volatile = new(StringComparer.Ordinal)
    {
        "PWD", "OLDPWD", "SHLVL", "_", "TERM", "TERM_PROGRAM", "TERM_PROGRAM_VERSION", "TERM_SESSION_ID", "COLORTERM", "COLUMNS", "LINES", "WINDOWID", "WINDOW", "STY",
        "TMUX", "TMUX_PANE", "SSH_AUTH_SOCK", "SSH_CLIENT", "SSH_CONNECTION", "SSH_TTY", "SSH_AGENT_PID", "XPC_FLAGS", "XPC_SERVICE_NAME", "ITERM_SESSION_ID", "ITERM_PROFILE",
        "SECURITYSESSIONID", "LaunchInstanceID", "GPG_TTY", "DISPLAY", "WAYLAND_DISPLAY", "SFAH_TRACE_DIR", "LD_PRELOAD",
        "SFAH_BUILD_LOG", "TRACEPARENT", "AI_AGENT", "CLAUDECODE", "MISE_PROJECT_ROOT", "MISE_CONFIG_ROOT",
    };

    /// <summary>
    /// Переменные самих агентов и менеджеров окружений: сеанс, сокет, счётчик, прежнее состояние оболочки. У каждого агента они свои, и иначе
    /// ни один не воспользовался бы сборкой другого.
    /// </summary>
    internal static readonly string[] Sessions = ["CLAUDE_", "CODEX_", "CURSOR_", "GEMINI_CLI_", "CCR_", "__MISE_", "DIRENV_", "VSCODE_"];

    /// <summary>Переменная не из ключа, которую называет команда или файл программы из worktree. Короткие имена вроде TERM встречаются в любом тексте.</summary>
    public static string? Mentioned(string script, IEnumerable<string> files)
    {
        string[] names = [.. Volatile.Where(name => name.Length > 7 && !name.StartsWith("SFAH_", StringComparison.Ordinal)), .. Sessions];
        if (Volatile.Concat(Sessions).FirstOrDefault(name => name.Length > 1 && System.Text.RegularExpressions.Regex.IsMatch(script, $@"\$\{{?{name}")) is { } used)
            return used;
        foreach (var file in files.Where(file => Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe" or ".js" or ".mjs" or ".cjs" or ".ts" or ".py" or ".rb" or ".sh" or ".ps1" or ".cs" or ".csx" or "" && !file.Contains("/node_modules/", StringComparison.Ordinal)))
        {
            if (new FileInfo(file) is not { Exists: true, Length: < 8 << 20 })
                continue;
            var text = File.ReadAllBytes(file).AsSpan();
            foreach (var name in names)
                if (text.IndexOf(Encoding.UTF8.GetBytes(name)) >= 0 || text.IndexOf(Encoding.Unicode.GetBytes(name)) >= 0)
                    return name;
        }
        return null;
    }

    /// <summary>Те, что задаёт не сам движок.</summary>
    internal static IEnumerable<string> Names => Volatile.Where(name => name != "_" && !name.StartsWith("SFAH_", StringComparison.Ordinal) && name != "LD_PRELOAD");

    private static readonly System.Text.RegularExpressions.Regex s_words = new($@"(?<!\w)(?:{string.Join('|', Names)}|(?:{string.Join('|', Sessions)})\w*)(?!\w)", System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        s_properties = new($@"\$\(\s*({string.Join('|', Names)}|_|(?:{string.Join('|', Sessions)})\w*)(?!\w)", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Имя целым словом где угодно в тексте: в функции, в кавычках, в коде задачи.</summary>
    internal static System.Text.RegularExpressions.Regex Words() => s_words;

    /// <summary>То же как свойство MSBuild: там регистр не важен.</summary>
    internal static System.Text.RegularExpressions.Regex Properties() => s_properties;

    internal static bool IsVolatile(string name) => Volatile.Contains(name) || Sessions.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    public static string Of(IReadOnlyDictionary<string, string> environment)
    {
        var text = new StringBuilder();
        foreach (var (name, value) in environment.Where(pair => !IsVolatile(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
            text.Append(name).Append('=').Append(value).Append('\0');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
