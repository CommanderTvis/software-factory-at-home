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
        var connection = Listen();
        while (!_stopped.IsSet)
        {
            connection.WaitForConnection();
            var accepted = connection;
            // Следующий слушатель появляется раньше, чем закончится этот запрос: вместе с последним .NET закрывает
            // и сам сокет, а отказ в соединении демон принимает за падение воркера.
            connection = Listen();
            new Thread(() => Handle(accepted)) { IsBackground = true, Name = "request" }.Start();
        }
    }

    private NamedPipeServerStream Listen() => new(
        pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);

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
        "compile" => host.Outputs.Note(request, host.OnCompilerThread(() => host.Compile(request, cancellationToken))),
        "prepare" => host.Outputs.Prepare(request, cancellationToken),
        "record" => host.Outputs.Record(request),
        "check" => host.Check(request, cancellationToken),
        "verify" => host.Verify(request, cancellationToken),
        "cancel" => Cancel(request),
        "stats" => new Response { Stats = host.GetStats() },
        "trim" => host.Trim(),
        "shed" => host.Trim(idle: true),
        "collect" => host.Release(),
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
