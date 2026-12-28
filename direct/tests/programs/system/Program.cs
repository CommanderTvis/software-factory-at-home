// Файлы, пути, процессы, среда, потоки ввода-вывода.
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;

var root = Directory.CreateDirectory("root").FullName;
var file = Path.Combine(root, "a.txt");
File.WriteAllText(file, "line one\nстрока два\r\nthree");
File.AppendAllLines(file, ["", "four"]);
Console.WriteLine($"{File.ReadAllLines(file).Length} {new FileInfo(file).Length} {File.ReadLines(file).Skip(1).First()} {File.Exists(file)} {Path.GetExtension(file)} {Path.GetFileNameWithoutExtension(file)}");
Directory.CreateDirectory(Path.Combine(root, "x/y/z"));
File.WriteAllBytes(Path.Combine(root, "x/y/data.bin"), Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray());
File.Copy(file, Path.Combine(root, "x/copy.txt"));
File.Move(Path.Combine(root, "x/copy.txt"), Path.Combine(root, "x/moved.txt"));
Console.WriteLine(string.Join(' ', Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p)).Order(StringComparer.Ordinal)));
using (var stream = new FileStream(Path.Combine(root, "x/y/data.bin"), FileMode.Open, FileAccess.ReadWrite))
{
    stream.Seek(-10, SeekOrigin.End);
    Console.Write($"{stream.ReadByte()} {stream.Position} ");
    stream.SetLength(4000);
    stream.Position = 256;
    stream.Write([9, 9, 9]);
    var buffer = new byte[4];
    stream.ReadExactly(buffer);
    Console.WriteLine($"{string.Join(',', buffer)} {stream.Length}");
    try
    {
        stream.Position = 3999;
        stream.ReadExactly(buffer);
    }
    catch (EndOfStreamException e)
    {
        Console.WriteLine(e.Message);
    }
}
foreach (var action in new Action[] { () => File.ReadAllText("missing.txt"), () => File.ReadAllText("no/such/dir.txt"), () => File.OpenRead(root), () => Directory.Delete(root), () => File.WriteAllText("/proc/nope", "x"), () => Path.GetFullPath("") })
    try
    {
        action();
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
    {
        Console.WriteLine($"{e.GetType().Name} {e.Message.Replace(Environment.CurrentDirectory, "<here>")}");
    }
Console.WriteLine($"{Path.Combine("a", "/b", "c")} {Path.GetFullPath("../x", "/one/two")} {Path.Join("a/", "/b")} {Path.ChangeExtension("f.tar.gz", "zip")} {Path.GetDirectoryName("/a/b/")}");
await using (var writer = new StreamWriter(Path.Combine(root, "async.txt")))
    for (var i = 0; i < 1000; i++)
        await writer.WriteLineAsync($"async {i}");
using (var reader = new StreamReader(Path.Combine(root, "async.txt")))
{
    var lines = 0;
    while (await reader.ReadLineAsync() is not null)
        lines++;
    Console.WriteLine($"{lines} {reader.EndOfStream}");
}
using (var map = MemoryMappedFile.CreateFromFile(Path.Combine(root, "x/y/data.bin")))
using (var view = map.CreateViewAccessor(100, 10))
    Console.WriteLine($"{view.ReadInt32(0):x} {view.Capacity >= 10}");
using (var binary = new BinaryWriter(File.Create(Path.Combine(root, "b"))))
{
    binary.Write(1.5);
    binary.Write("text");
    binary.Write7BitEncodedInt(300);
    binary.Write(12.5m);
}
using (var binary = new BinaryReader(File.OpenRead(Path.Combine(root, "b"))))
    Console.WriteLine($"{binary.ReadDouble().ToString(System.Globalization.CultureInfo.InvariantCulture)} {binary.ReadString()} {binary.Read7BitEncodedInt()} {binary.ReadDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture)}");
File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
File.SetUnixFileMode(file, UnixFileMode.UserRead);
File.CreateSymbolicLink(Path.Combine(root, "link"), file);
Console.WriteLine($"{File.GetLastWriteTimeUtc(file):O} {File.GetUnixFileMode(file)} {File.ResolveLinkTarget(Path.Combine(root, "link"), true)!.Name} {File.GetAttributes(root)}");
var watched = new TaskCompletionSource<string>();
using (var watcher = new FileSystemWatcher(root) { EnableRaisingEvents = true })
{
    watcher.Created += (_, e) => watched.TrySetResult(e.Name!);
    File.WriteAllText(Path.Combine(root, "seen"), "");
    Console.WriteLine(await watched.Task.WaitAsync(TimeSpan.FromSeconds(10)));
}
Directory.Delete(root, recursive: true);

using (var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "read x; echo got $x $VALUE; echo err >&2; exit 7"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, Environment = { ["VALUE"] = "v" } })!)
{
    process.StandardInput.WriteLine("input");
    var error = process.StandardError.ReadToEndAsync();
    Console.Write($"{process.StandardOutput.ReadToEnd().Trim()} {(await error).Trim()} ");
    await process.WaitForExitAsync();
    Console.WriteLine($"{process.ExitCode} {process.HasExited}");
}
using (var process = Process.Start("sleep", "100"))
{
    process.Kill();
    process.WaitForExit();
    Console.WriteLine(process.ExitCode);
}
try
{
    Process.Start("/no/such/program");
}
catch (System.ComponentModel.Win32Exception e)
{
    Console.WriteLine($"{e.NativeErrorCode} {e.Message}");
}
Environment.SetEnvironmentVariable("MINE", "1");
Console.WriteLine($"{Environment.GetEnvironmentVariable("MINE")} {Environment.GetEnvironmentVariable("LANG")} {Environment.ExpandEnvironmentVariables("%MINE%-%TZ%")} {Environment.OSVersion.Platform} {Environment.Is64BitProcess} {Environment.NewLine.Length} {Environment.GetCommandLineArgs().Length} {AppContext.TargetFrameworkName ?? "none"} {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} {TimeZoneInfo.Local.Id} {Environment.UserInteractive}");
Console.WriteLine($"{AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out _)} {System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported} {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");

using (var server = new AnonymousPipeServerStream(PipeDirection.Out))
using (var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle))
{
    var read = Task.Run(() => new StreamReader(client).ReadToEnd());
    using (var writer = new StreamWriter(server))
        writer.Write(new string('p', 100_000));
    Console.WriteLine((await read).Length);
}
var watch = Stopwatch.StartNew();
Thread.Sleep(20);
Console.WriteLine(watch.ElapsedMilliseconds is >= 19 and < 5000);
