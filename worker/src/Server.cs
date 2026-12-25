using System.IO.Pipes;

namespace Sfah.Worker;

/// <summary>Принимает соединения демона. Имя канала на macOS и Linux — путь к Unix-сокету.</summary>
internal sealed class Server(CompilerHost host, string pipe)
{
    private readonly ManualResetEventSlim _stopped = new();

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
                Response response;
                try
                {
                    response = Dispatch(request);
                }
                catch (Exception e)
                {
                    response = new Response { ExitCode = 1, Error = e.ToString() };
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

    private Response Dispatch(Request request) => request.Op switch
    {
        "compile" => host.OnCompilerThread(() => host.Compile(request)),
        "check" => host.Check(request),
        "verify" => host.Verify(request),
        "stats" => new Response { Stats = host.GetStats() },
        "trim" => host.Trim(),
        "shutdown" => new Response(),
        _ => new Response { ExitCode = 1, Error = $"неизвестная операция {request.Op}" },
    };
}
