//:run script
//:run markdown
//:run template
//:run yaml
//:run cli build --level 3 --name x a.txt b.txt
//:run cli build --level nope
//:run cli --help
// Чужой код: интерпретатор JavaScript, Markdown, шаблоны, YAML и разбор командной строки из открытых библиотек.
using System.CommandLine;
using Jint;
using Markdig;
using Scriban;
using YamlDotNet.RepresentationModel;

switch (args[0])
{
    case "script":
        var engine = new Engine();
        engine.SetValue("print", new Action<object?>(o => Console.WriteLine(o)));
        engine.Execute("""
            function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
            print(fib(20));
            class Animal { #name; constructor(n) { this.#name = n; } get name() { return this.#name; } speak() { return `${this.name} speaks`; } }
            class Dog extends Animal { speak() { return super.speak() + ' woof'; } }
            print(new Dog('Rex').speak());
            const m = new Map([['a', 1], ['b', { c: [1, 2, 3] }]]);
            print(JSON.stringify([...m.entries()]));
            print([5, 1, 4].sort((a, b) => a - b).map(x => x * 2).join());
            print('2026-01-02'.replace(/(\d+)-(\d+)-(\d+)/, '$3.$2.$1'));
            print([0, 1, 2, 3].reduce((a, b) => a + b, 0));
            try { null.x } catch (e) { print(e.name + ': ' + e.message); }
            let sieve = new Array(5000).fill(true), count = 0;
            for (let i = 2; i < 5000; i++) { if (sieve[i]) { count++; for (let j = i * i; j < 5000; j += i) sieve[j] = false; } }
            print(count);
            print([0.1 + 0.2, 1e21, -0, 1 / 3, NaN, 123456789.125].map(String).join(' '));
            """);
        Console.WriteLine(engine.Evaluate("({ a: 1, b: [2, 3] }).b.length + 40"));
        try
        {
            engine.Execute("let x = ;");
        }
        catch (Exception e)
        {
            Console.WriteLine($"{e.GetType().Name} {e.Message}");
        }
        break;
    case "markdown":
        var text = new StringWriter();
        for (var i = 0; i < 20; i++)
            text.WriteLine($"# Title {i}\n\nText *with* **emphasis** `code {i}` and [link](http://x/{i} \"t\").\n\n- one\n  - nested {i}\n- [x] done\n\n| a | b |\n|---|:-:|\n| {i} | ~~s~~ |\n\n```cs\nvar x = {i};\n```\n\n> quote<br>\n\nNote[^{i}]\n\n[^{i}]: foot\n");
        Console.WriteLine(Markdown.ToHtml(text.ToString(), new MarkdownPipelineBuilder().UseAdvancedExtensions().Build()));
        break;
    case "template":
        var template = Template.Parse("{{ for x in 1..5 }}{{ x * factor }}{{ if !for.last }}, {{ end }}{{ end }} {{ name | string.upcase }} {{ [3,1,2] | array.sort | array.join '-' }} {{ 1.5 | math.round }}");
        var model = new Scriban.Runtime.ScriptObject { ["factor"] = 3, ["name"] = "scriban" };
        Console.WriteLine(template.Render(model));
        Console.WriteLine(string.Join('\n', Template.Parse("{{ for x in }}").Messages));
        break;
    case "yaml":
        var yaml = new YamlStream();
        yaml.Load(new StringReader("a: 1\nlist:\n  - x\n  - {k: v, n: [1, 2]}\nbase: &b {q: 1}\nref: *b\ntext: |\n  line1\n  line2\n"));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        foreach (var (key, value) in root.Children)
            Console.WriteLine($"{key}: {value}");
        yaml.Save(Console.Out, false);
        try
        {
            new YamlStream().Load(new StringReader("a: [1, 2\nb: }"));
        }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            Console.WriteLine($"{e.GetType().Name} {e.Message}");
        }
        break;
    case "cli":
        var level = new Option<int>("--level") { Description = "how much" };
        var name = new Option<string>("--name") { DefaultValueFactory = _ => "none" };
        var files = new Argument<string[]>("files");
        var build = new Command("build", "builds") { level, name, files };
        build.SetAction(r => Console.WriteLine($"{r.GetValue(level)} {r.GetValue(name)} {string.Join('+', r.GetValue(files)!)}"));
        return new RootCommand("sample") { build }.Parse(args[1..]).Invoke();
}
return 0;
