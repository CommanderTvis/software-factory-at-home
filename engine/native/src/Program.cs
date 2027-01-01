using System.Globalization;
using Sfah.Engine;
using Sfah.Native;

// Одна программа в двух ролях: движок и узел MSBuild, в котором работают задачи, не готовые к потокам. Узел запускает сам MSBuild,
// для него эта программа — ещё одна папка с файлом MSBuild, а .NET лежит там, где он указал приложению.
var isNode = args.Any(argument => argument.StartsWith("/nodemode:", StringComparison.OrdinalIgnoreCase));
var sdk = isNode
    ? Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, "sdk", Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)))
    : args[Array.IndexOf(args, "--sdk") + 1];
Compiled.Use(Path.TrimEndingDirectorySeparator(sdk) + Path.DirectorySeparatorChar, Known.Names, Known.Paths);
// Узлу некому объяснить причину. Когда он завершается, MSBuild сообщает об ошибке задачи, а по ней движок и поймёт, что сборку надо повторить.
Action<string> miss = isNode ? static _ => Environment.FailFast(null) : NativeCode.Miss;
Compiled.Miss = miss;
Compiled.IsNode = isNode;
// Задача может поймать такую ошибку и записать не то, что записала бы на среде выполнения, поэтому дальше её не пускаем.
AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
{
    if (e.Exception is PlatformNotSupportedException or MissingMemberException || e.Exception is NotSupportedException && e.Exception.Message.Contains("native code", StringComparison.Ordinal))
        miss($"{e.Exception.GetType().Name} in {new System.Diagnostics.StackTrace(1).GetFrames().Select(frame => frame.ToString()).FirstOrDefault(frame => !frame.StartsWith("System.", StringComparison.Ordinal) && !frame.Contains("OnFirstChanceException", StringComparison.Ordinal))?.Split('(', '+')[0] ?? "MSBuild"}");
};
NativeCode.SdkDir = Path.TrimEndingDirectorySeparator(sdk);
NativeCode.RuntimeDir = Compiled.RuntimeDirectory;
if (isNode)
{
    Sfah.Engine.Program.FindItself(sdk);
    return Microsoft.Build.CommandLine.MSBuildApp.Main(args);
}
NativeCode.Has = Compiled.Has;
NativeCode.Mark = static isOurs => Compiled.IsOurs = isOurs;
// Переводы сообщений лежат в сателлитных сборках, а их машинному коду не загрузить.
if (CultureInfo.CurrentUICulture is var language && language.TwoLetterISOLanguageName is not ("en" or "iv"))
    NativeCode.Refuse($"messages in {language.Name}");
if (args.Contains("--fault"))
    NativeCode.Refuse("a pretended failure");
return Sfah.Engine.Program.Main(args);
