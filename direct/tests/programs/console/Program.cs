//:run read
//:run lines
//:run none
//:stdin first line\nвторая\n\n12 34\nlast without newline
// Ввод и вывод консоли.
switch (args[0])
{
    case "read":
        int c;
        var sum = 0;
        while ((c = Console.Read()) >= 0)
            sum += c;
        Console.WriteLine(sum);
        break;
    case "lines":
        var number = 0;
        while (Console.ReadLine() is { } line)
            Console.WriteLine($"{++number}: {line} ({line.Length})");
        Console.WriteLine($"{Console.IsInputRedirected} {Console.IsOutputRedirected}");
        break;
    case "none":
        Console.Out.Write("no newline");
        Console.Error.WriteLine("to stderr");
        Console.Write("{0} {1:X}", "formatted", 255);
        Console.Write(new[] { 'c', 'h' });
        Console.OpenStandardOutput().Write("raw\n"u8);
        var buffered = new StringWriter();
        var old = Console.Out;
        Console.SetOut(buffered);
        Console.Write("captured");
        Console.SetOut(old);
        Console.WriteLine(buffered.ToString().Length);
        Console.WriteLine($"{Console.OutputEncoding.WebName} {Console.In.ReadToEnd().Length}");
        break;
}
return 5;
