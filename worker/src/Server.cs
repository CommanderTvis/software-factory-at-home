using System.Collections.Concurrent;
using System.IO.Pipes;

namespace Sfah.Worker;

/// <summary>Принимает соединения демона. Имя канала на macOS и Linux — путь к Unix-сокету.</summary>
internal sealed class Server(CompilerHost host, string pipe)
{
    private readonly ManualResetEventSlim _stopped = new();
    private readonly ConcurrentDictionary<ulong, CancellationTokenSource> _running = new();

    public int Run()
    {
        var acceptor = new Thread(Accept) { IsBackground = true, Name = "accept" };
        acceptor.Start();
        _stopped.Wait();
        return 0;
    }

    private void Accept()
    {
        while (!_stopped.IsSet)
        {
            var connection = new NamedPipeServerStream(
                pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
            connection.WaitForConnection();
            new Thread(() => Handle(connection)) { IsBackground = true, Name = "request" }.Start();
        }
    }

    private void Handle(NamedPipeServerStream connection)
    {
        using (connection)
        {
            try
            {
                if (Frame.Read(connection) is not { } request)
                    return;
                var cancellation = new CancellationTokenSource();
                if (request is { Id: { } id, Op: not "cancel" })
                    _running[id] = cancellation;
                Response response;
                try
                {
                    response = Dispatch(request, cancellation.Token);
                }
                catch (Exception) when (cancellation.IsCancellationRequested)
                {
                    response = new Response { ExitCode = 1, Error = "запрос отменён" };
                }
                catch (Exception e)
                {
                    response = new Response { ExitCode = 1, Error = e.ToString() };
                }
                finally
                {
                    if (request.Id is { } finished)
                        _running.TryRemove(new(finished, cancellation));
                }
                Frame.Write(connection, response);
                if (request.Op == "shutdown")
                    _stopped.Set();
            }
            catch (IOException)
            {
                // Клиент отключился, отвечать некому.
            }
        }
    }

    private Response Dispatch(Request request, CancellationToken cancellationToken) => request.Op switch
    {
        "compile" => host.OnCompilerThread(() => host.Compile(request, cancellationToken)),
        "check" => host.Check(request, cancellationToken),
        "verify" => host.Verify(request, cancellationToken),
        "cancel" => Cancel(request),
        "stats" => new Response { Stats = host.GetStats() },
        "trim" => host.Trim(),
        "shutdown" => new Response(),
        _ => new Response { ExitCode = 1, Error = $"неизвестная операция {request.Op}" },
    };

    /// <summary>Запрос с таким номером мог уже закончиться, поэтому неизвестный номер — не ошибка.</summary>
    private Response Cancel(Request request)
    {
        if (request.Id is { } id && _running.TryGetValue(id, out var cancellation))
            cancellation.Cancel();
        return new Response();
    }
}
