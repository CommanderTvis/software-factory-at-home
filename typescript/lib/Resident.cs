// Режимы, которые остаются в памяти: --watch, языковой сервер (LSP) и tsserver из TypeScript 6. Одинаковый ход: запустить, дождаться
// ответа, замерить память сразу и после простоя, внести правку тела функции, дождаться ответа, замерить снова.
#:include Box.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <param name="Ready">Секунды до первого ответа.</param>
/// <param name="Idle">Процессорных секунд за секунду простоя.</param>
/// <param name="Edited">Секунды от первой правки до ответа.</param>
/// <param name="Again">То же для второй правки той же функции.</param>
internal sealed record Residence(string Status, double Ready, double Peak, Memory Settled, Memory Rested, double Idle, double Edited, double Again, Memory After);

internal static class Resident
{
    /// <summary>Столько ждём перед замером памяти, и столько простоя после: сборщики мусора отдают память не сразу.</summary>
    public const int SettleSeconds = 5, RestSeconds = 15;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    public static Residence Measure(Box box, Checker checker, Subject subject, string mode, int number)
    {
        var file = Path.Combine(subject.At(1), subject.Body.File);
        var original = File.ReadAllText(file);
        var edited = subject.Body.Apply(original, number);
        var clock = Stopwatch.StartNew();
        using var process = box.Start(checker.Keep(subject, mode), input: true);
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            using ISession session = mode switch { "watch" => new Watch(process), "lsp" => new Lsp(process, subject.At(1)), _ => new Tsserver(process) };
            session.Open(file, original);
            var ready = clock.Elapsed.TotalSeconds;
            Thread.Sleep(TimeSpan.FromSeconds(SettleSeconds));
            var settled = Box.Now();
            var cpu = Box.Cpu();
            Thread.Sleep(TimeSpan.FromSeconds(RestSeconds));
            var idle = (Box.Cpu() - cpu) / RestSeconds;
            var rested = Box.Now();
            clock.Restart();
            session.Change(file, original, edited);
            var seconds = clock.Elapsed.TotalSeconds;
            var next = subject.Body.Apply(original, number + 500);
            clock.Restart();
            session.Change(file, edited, next);
            var again = clock.Elapsed.TotalSeconds;
            Thread.Sleep(TimeSpan.FromSeconds(SettleSeconds));
            var after = Box.Now();
            var peak = Peak();
            session.Prove(file, next);
            return new("ok", ready, peak, settled, rested, idle, seconds, again, after);
        }
        catch (EndOfStreamException)
        {
            process.WaitForExit(10_000);
            return new($"exit{(process.HasExited ? process.ExitCode : -1)}", 0, 0, default, default, 0, 0, 0, default);
        }
        finally
        {
            Box.Kill();
            File.WriteAllText(file, original);
        }
    }

    private static double Peak() => Box.Pids().Sum(pid => double.Parse(
        File.ReadLines($"/proc/{pid}/status").First(l => l.StartsWith("VmHWM", StringComparison.Ordinal)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024);

    private interface ISession : IDisposable
    {
        void Open(string file, string text);
        void Change(string file, string before, string after);

        /// <summary>Вносит ошибку типа и убеждается, что ответ её называет: иначе замерено не то.</summary>
        void Prove(string file, string text);
    }

    private static string Broken(string text) => "const probeError: string = 1;\n" + text;

    private static void Expect(string answer)
    {
        if (!answer.Contains("2322"))
            throw new Refusal($"внесённая ошибка типа не найдена: {answer[..Math.Min(300, answer.Length)]}");
    }

    private sealed class Watch(Process process) : ISession
    {
        public void Open(string file, string text) => Wait();

        public void Change(string file, string before, string after)
        {
            File.WriteAllText(file, after);
            Wait();
        }

        public void Prove(string file, string text)
        {
            File.WriteAllText(file, Broken(text));
            Expect(Wait());
        }

        private string Wait()
        {
            var seen = new StringBuilder();
            using var limit = new CancellationTokenSource(Limit);
            while (process.StandardOutput.ReadLineAsync(limit.Token).AsTask().Result is { } line)
                if (line.Contains("Watching for file changes"))
                    return seen.ToString();
                else
                    seen.AppendLine(line);
            throw new EndOfStreamException();
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Сообщения с заголовком Content-Length: так пишут и LSP, и tsserver.</summary>
    private abstract class Framed(Process process) : ISession
    {
        private readonly Stream output = process.StandardOutput.BaseStream;
        private int number;

        protected int Next() => ++number;

        protected void Write(string text)
        {
            process.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes(text));
            process.StandardInput.BaseStream.Flush();
        }

        protected JsonNode Read()
        {
            var length = 0;
            for (var line = Line(); line.Length > 0 || length == 0; line = Line())
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line.Split(':')[1], CultureInfo.InvariantCulture);
            var body = new byte[length];
            output.ReadExactly(body);
            return JsonNode.Parse(body)!;
        }

        private string Line()
        {
            var line = new StringBuilder();
            for (var c = output.ReadByte(); c != '\n'; c = output.ReadByte())
                if (c < 0)
                    throw new EndOfStreamException();
                else if (c != '\r')
                    line.Append((char)c);
            return line.ToString();
        }

        public abstract void Open(string file, string text);

        public abstract void Change(string file, string before, string after);

        /// <summary>Последний ответ с ошибками файла.</summary>
        protected string Answer { get; set; } = "";

        public void Prove(string file, string text)
        {
            Change(file, text, Broken(text));
            Expect(Answer);
        }

        public void Dispose()
        {
        }
    }

    private sealed class Lsp(Process process, string root) : Framed(process)
    {
        private int version = 1;

        private static string Uri(string path) => new Uri(path).AbsoluteUri;

        public override void Open(string file, string text)
        {
            Ask("initialize", new JsonObject
            {
                ["processId"] = Environment.ProcessId,
                ["rootUri"] = Uri(root),
                ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = Uri(root), ["name"] = "root" }),
                ["capabilities"] = new JsonObject { ["textDocument"] = new JsonObject { ["diagnostic"] = new JsonObject() } },
            });
            Send("initialized", new JsonObject());
            Send("textDocument/didOpen", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = Uri(file), ["languageId"] = "typescript", ["version"] = version, ["text"] = text } });
            Diagnose(file);
        }

        public override void Change(string file, string before, string after)
        {
            Send("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = Uri(file), ["version"] = ++version },
                ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = after }),
            });
            Diagnose(file);
        }

        private void Diagnose(string file) => Answer = Ask("textDocument/diagnostic", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = Uri(file) } });

        private void Send(string method, JsonObject parameters, int? id = null)
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };
            if (id is not null)
                message["id"] = id;
            Post(message);
        }

        private void Post(JsonObject message)
        {
            var text = message.ToJsonString();
            Write($"Content-Length: {Encoding.UTF8.GetByteCount(text)}\r\n\r\n{text}");
        }

        private string Ask(string method, JsonObject parameters)
        {
            var id = Next();
            Send(method, parameters, id);
            while (true)
            {
                var message = Read();
                if (message["method"] is null)
                {
                    if (message["id"]?.ToString() != $"{id}")
                        continue;
                    if (message["error"] is { } error)
                        throw new Refusal($"{method}: {error.ToJsonString()}");
                    return message.ToJsonString();
                }
                // Вопросы сервера к редактору: настройки по умолчанию, на остальное пустой ответ.
                if (message["id"] is { } question)
                    Post(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = question.DeepClone(),
                        ["result"] = (string?)message["method"] == "workspace/configuration" ? new JsonArray([.. message["params"]!["items"]!.AsArray().Select(_ => (JsonNode?)null)]) : null,
                    });
            }
        }
    }

    private sealed class Tsserver(Process process) : Framed(process)
    {
        public override void Open(string file, string text)
        {
            Send("open", new JsonObject { ["file"] = file });
            Diagnose(file);
        }

        public override void Change(string file, string before, string after)
        {
            // Правка — вставка целой строки: место это первая строка, которая отличается.
            var (old, now) = (before.Split('\n'), after.Split('\n'));
            var at = old.Zip(now).TakeWhile(p => p.First == p.Second).Count();
            Send("change", new JsonObject { ["file"] = file, ["line"] = at + 1, ["offset"] = 1, ["endLine"] = at + 1, ["endOffset"] = 1, ["insertString"] = now[at] + "\n" });
            Diagnose(file);
        }

        private int Send(string command, JsonObject arguments)
        {
            var id = Next();
            Write(new JsonObject { ["seq"] = id, ["type"] = "request", ["command"] = command, ["arguments"] = arguments }.ToJsonString() + "\n");
            return id;
        }

        private void Diagnose(string file)
        {
            var id = Send("semanticDiagnosticsSync", new JsonObject { ["file"] = file });
            while (true)
            {
                var message = Read();
                if ((string?)message["type"] != "response" || (int?)message["request_seq"] != id)
                    continue;
                if ((bool?)message["success"] != true)
                    throw new Refusal($"tsserver: {message["message"]}");
                Answer = message.ToJsonString();
                return;
            }
        }
    }
}
