using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sfah.Engine;
using Sfah.Worker.Engine;

namespace Sfah.Worker;

/// <summary>Принимает соединения демона. Имя канала на macOS и Linux — путь к Unix-сокету.</summary>
internal sealed class Server(CompilerHost host, IBuildEngine engine, IProjectEvaluator evaluator, Hosts hosts, string pipe)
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
                    response = request.Op == "assist" ? Assist(request, connection, cancellation.Token) : Dispatch(request, cancellation.Token);
                }
                catch (Exception) when (cancellation.IsCancellationRequested)
                {
                    response = new Response { ExitCode = 1, Error = "request cancelled" };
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
                // Показатели демон спрашивает между делом, и там он падений не ждёт.
                if (request.Op is "compile" or "check" or "verify" or "build" && host.TakeLost() is { Length: > 0 } lost)
                    response = response with { Lost = lost };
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
        "build" => Build(request, cancellationToken),
        "packages" => new Response { Output = JsonSerializer.Serialize(evaluator.GetPackages(Evaluation(request), cancellationToken), EvaluationJson.Default.ProjectPackagesArray) },
        "evaluate" => new Response { Output = JsonSerializer.Serialize(evaluator.Evaluate(Evaluation(request), cancellationToken), EvaluationJson.Default.HostEvaluationArray) },
        "cancel" => Cancel(request),
        "stats" => new Response { Stats = host.GetStats() with { IsEngineNative = hosts.IsNative, EngineHelped = hosts.Reasons } },
        "trim" => host.Trim(),
        "shed" => Shed(),
        "collect" => host.Release(),
        "shutdown" => new Response(),
        _ => new Response { ExitCode = 1, Error = $"unknown operation {request.Op}" },
    };

    /// <summary>Просьба воркера в машинном коде: вести уходят по мере готовности, ответ последним.</summary>
    private Response Assist(Request request, Stream connection, CancellationToken cancellationToken)
    {
        var asked = request.Assist!;
        var writing = new Lock();
        void Tell(Assisted news)
        {
            lock (writing)
                Frame.Write(connection, new Response { Assisted = news });
        }
        var response = host.OnCompilerThread(() => host.Compile(
            request with { Op = "compile", Assist = null, WantReference = asked.WantReference, IsReferenceLate = asked.IsReferenceLate, IsReadyOnly = asked.IsReadyOnly, OutputRoot = asked.OutputRoot, Path = asked.Path },
            cancellationToken, asked.WantsReferenceEarly ? reference => Tell(new Assisted { News = Assisted.Reported, Reference = reference }) : null,
            asked.WantsEmitted ? () => Tell(new Assisted { News = Assisted.Written }) : null));
        return response with { Assisted = new Assisted { Reference = response.Reference, IsPostponed = response.IsPostponed } };
    }

    private static EvaluationOrder Evaluation(Request request) => new(request.Args, request.Properties, request.Environment);

    private Response Shed()
    {
        hosts.Release();
        return host.Trim(idle: true);
    }

    private Response Build(Request request, CancellationToken cancellationToken)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var answer = engine.Build(new BuildOrder(request.Target, request.Root, request.Configuration, request.Properties)
        {
            Cwd = request.Cwd, Verbosity = request.Verbosity, Summary = request.Summary, Environment = request.Environment, Restore = !request.NoRestore, Fresh = request.NoCache, Compiler = request.Compiler,
        }, cancellationToken);
        return new Response
        {
            ExitCode = answer.Projects.Length > 0 || !answer.IsFailed && answer.Refusal is null ? 0 : 1,
            Output = answer.Output, Console = answer.Console, Refusal = answer.Refusal, Work = answer.Work, Projects = answer.Projects.Length, Milliseconds = watch.Elapsed.TotalMilliseconds,
        };
    }

    /// <summary>Запрос с таким номером мог уже закончиться, поэтому неизвестный номер — не ошибка.</summary>
    private Response Cancel(Request request)
    {
        if (request.Id is { } id && _running.TryGetValue(id, out var cancellation))
            cancellation.Cancel();
        return new Response();
    }
}

[JsonSerializable(typeof(ProjectPackages[]))]
[JsonSerializable(typeof(HostEvaluation[]))]
internal sealed partial class EvaluationJson : JsonSerializerContext;
