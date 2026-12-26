using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using App.Web;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace App;

internal static class Program
{
    /// <summary>Without arguments the window stays open. <c>--check</c> uses every part, prints what it saw and leaves.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var web = LocalServer.Start(Stamp);
        Console.WriteLine($"server {web.Address}");
        bool isCheck = args.Contains("--check");
        var builder = AppBuilder.Configure<ControlCatalog.App>().UsePlatformDetect().LogToTrace().AfterSetup(_ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window } desktop)
                {
                    void Ready(object? sender, EventArgs e)
                    {
                        window.Opened -= Ready;
                        // The first frame has been drawn when work of lower priority runs.
                        Dispatcher.UIThread.Post(() =>
                        {
                            Console.WriteLine($"ready {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:0} ms");
                            if (isCheck)
                                desktop.Shutdown(Check(web));
                        }, DispatcherPriority.Background);
                    }
                    if (window.IsVisible)
                        Ready(null, EventArgs.Empty);
                    else
                        window.Opened += Ready;
                }
            }, DispatcherPriority.Send);
        });
        int code = builder.StartWithClassicDesktopLifetime([.. args.Where(arg => arg != "--check")]);
        web.Stop();
        return code;
    }

    private static string Stamp => typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(one => one.Key == "VersionStamp").Value ?? "";

    private static int Check(LocalServer web)
    {
        Console.WriteLine($"stamp {Stamp}");
        foreach (var (name, run) in Parts.Modules)
            Console.WriteLine($"{name} {run(17)}");
        foreach (var view in Parts.Views())
            Console.WriteLine($"view {view}");
        Console.WriteLine($"native {Native.Libraries.Check()}");
        foreach (var path in new[] { "/state", "/sum/20/22", "/missing" })
            Console.WriteLine($"{path} {web.Ask(path)}");
        var helper = Path.Combine(AppContext.BaseDirectory, "helper", "Helper");
        using var process = Process.Start(new ProcessStartInfo(helper, ["7"]) { RedirectStandardOutput = true })!;
        Console.WriteLine($"helper {process.StandardOutput.ReadToEnd().Trim()}");
        process.WaitForExit();
        return process.ExitCode;
    }
}
