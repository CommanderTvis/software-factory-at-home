using System.Security.Cryptography;
using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>Окружение как вход сборки: проекты видят его переменные как свойства, а программы из задач — напрямую.</summary>
internal static class EnvironmentKey
{
    /// <summary>
    /// Меняются от вызова к вызову и от окна к окну, а на результат сборки не влияют. Проект, который всё же читает одну из них,
    /// получит значение, с которым собирался в последний раз.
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
    private static readonly string[] Sessions = ["CLAUDE_", "CODEX_", "CURSOR_", "GEMINI_CLI_", "CCR_", "__MISE_", "DIRENV_", "VSCODE_"];

    private static bool IsVolatile(string name) => Volatile.Contains(name) || Sessions.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    public static string Of(IReadOnlyDictionary<string, string> environment)
    {
        var text = new StringBuilder();
        foreach (var (name, value) in environment.Where(pair => !IsVolatile(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
            text.Append(name).Append('=').Append(value).Append('\0');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
