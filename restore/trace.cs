#!/usr/bin/env dotnet
// Куда уходит время штатного restore. NuGet сам сообщает о своих этапах событиями Microsoft-NuGet-Commands, здесь они
// пишутся в файл. Программа подключается к dotnet через DOTNET_STARTUP_HOOKS, поэтому сам SDK не меняется:
//   DOTNET_STARTUP_HOOKS=…/trace.dll SFAH_RESTORE_TRACE=файл dotnet restore
// Строка файла: миллисекунды эпохи и имя события. Разбирает их restore/measure.cs.
#:property PublishAot=false
#:property TargetFramework=net10.0
#:property SfahDisabled=true
#:property RollForward=LatestMajor

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Globalization;

Console.Error.WriteLine("это подключаемый модуль, см. начало restore/trace.cs");
return 1;

// Имя и пустое пространство имён заданы самим .NET.
#pragma warning disable CA1050, CA1812
internal sealed class StartupHook
{
    private static Listener? listener;

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SFAH_RESTORE_TRACE") is not { Length: > 0 } file)
            return;
        listener = new Listener();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => File.AppendAllLines(file, listener.Lines);
    }
}

internal sealed class Listener : EventListener
{
    public ConcurrentQueue<string> Lines { get; } = new();

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Microsoft-NuGet-Commands")
            EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        var now = new DateTimeOffset(eventData.TimeStamp.ToUniversalTime()).ToUnixTimeMilliseconds();
        Lines?.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{now}\t{eventData.EventName}"));
    }
}
