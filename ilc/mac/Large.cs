// Большая программа для замеров: размером с ту, ради которой делается раздельная сборка. Настоящей здесь нет, поэтому код пишет этот генератор,
// каждый раз один и тот же. 135 проектов и 237 000 строк C#, окно на Avalonia, сервер на ASP.NET Core. Подключается через #:include после Edits.cs.
using System.Text;

internal static class Large
{
    public const int Projects = 135, Lines = 236_000;
    private const int Views = 10;
    private const string Avalonia = "12.2.2";

    public static readonly Subject Subject = new("large", "Desktop app, 135 projects", null, null, "App", "large", "../Lib070/Stock03.cs", "total * 31 + 3", "total * 33 + 3");

    private static readonly string[] Words = ["Orders", "Clients", "Invoices", "Stock", "Routes", "Reports", "Tasks", "Messages", "Payments", "Devices", "Projects", "Users"];

    public static readonly Edit[] Edits =
    [
        new("nothing", Subject.Edited, "", ""),
        new("method body", Subject.Edited, Subject.From, Subject.To),
        new("new method", Subject.Edited, "    public int Weight(", "    public int Extra(int value) => value * 3;\n\n    public int Weight("),
        new("new type", Subject.Edited, "public sealed class Stock03Service", "public sealed class Extra { public int Count { get; set; } }\n\npublic sealed class Stock03Service"),
        new("new lambda", Subject.Edited, "OrderBy(item => item.Name", "Where(item => item.Id >= 0).OrderBy(item => item.Name"),
        new("body in the view model", "../Lib125/Clients01.cs", "total * 31 + 1", "total * 33 + 1"),
        new("body in the program itself", "Program.cs", "\"window \"", "\"the window \""),
        new("new field in a type that a few projects use", "../Lib048/Stock03.cs", "public sealed class Stock03Item\n{", "public sealed class Stock03Item\n{\n    public int Extra { get; set; }"),
        // Lib000 — основа всех проектов: её тип хранит в себе каждый, и компилировать приходится всё.
        new("new field in a type that every project uses", "../Lib000/Orders00.cs", "public sealed class Orders00Item\n{", "public sealed class Orders00Item\n{\n    public int Extra { get; set; }"),
    ];

    /// <summary>Пишет программу и восстанавливает пакеты. Возвращает папку проекта с Main.</summary>
    public static string Create(string name)
    {
        var root = Host.At($"artifacts/ilc/work/{name}");
        Host.Delete(root);
        void Write(string path, string text)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <InvariantGlobalization>true</InvariantGlobalization>
                <AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>
              </PropertyGroup>
            </Project>

            """);
        var left = Lines;
        for (var project = 0; project < Projects - 1; project++)
        {
            var quota = left / (Projects - project);
            var text = new StringBuilder("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n");
            foreach (var used in Uses(project))
                text.Append($"    <ProjectReference Include=\"../{Name(used)}/{Name(used)}.csproj\" />\n");
            if (IsView(project))
                text.Append($"    <PackageReference Include=\"Avalonia\" Version=\"{Avalonia}\" />\n");
            Write($"{Name(project)}/{Name(project)}.csproj", text.Append("  </ItemGroup>\n</Project>\n").ToString());
            for (var file = 0; quota > 0; file++)
            {
                var code = Feature(project, file);
                var count = code.Count(symbol => symbol == '\n');
                Write($"{Name(project)}/{Words[file % Words.Length]}{file:00}.cs", code);
                quota -= count;
                left -= count;
            }
            // Каждый класс нужен программе: иначе выпускная сборка выбросила бы почти всё.
            var files = Directory.GetFiles(Path.Combine(root, Name(project)), "*.cs").Select(path => Path.GetFileNameWithoutExtension(path)!).Order(StringComparer.Ordinal);
            Write($"{Name(project)}/Everything.cs", $"namespace {Name(project)};\n\npublic static class Everything\n{{\n    public static int Sum(int count) =>\n        {string.Join("\n        + ", files.Select(name => $"{name}Service.Sum(count) + new {name}ViewModel().Items.Count"))};\n}}\n");
            if (IsView(project))
            {
                Write($"{Name(project)}/Page.axaml", Page(project));
                Write($"{Name(project)}/Page.axaml.cs", $"using Avalonia.Controls;\n\nnamespace {Name(project)};\n\npublic partial class Page : UserControl\n{{\n    public Page() => InitializeComponent();\n}}\n");
            }
        }
        App(Write);
        var app = Path.Combine(root, "App");
        Ilc.Restore(app, Subject);
        return app;
    }

    private static string Name(int project) => $"Lib{project:000}";

    private static bool IsView(int project) => project >= Projects - 1 - Views;

    // Первые проекты общие, остальные берут несколько из прошлых: так устроены слои настоящей программы.
    private static int[] Uses(int project) => project == 0 ? [] : [.. new[] { 0, project / 3, project / 2, project - 1 - project % 7 }.Where(used => used >= 0 && used < project).Distinct().Order()];

    private static void App(Action<string, string> write)
    {
        var text = new StringBuilder($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <AssemblyName>large</AssemblyName>
                <RootNamespace>App</RootNamespace>
                <PublishAot>true</PublishAot>
                <!-- Для PlainText.cs: Avalonia открывает такое только по просьбе, версия у нас закреплена. -->
                <AvaloniaAccessUnstablePrivateApis>true</AvaloniaAccessUnstablePrivateApis>
              </PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <PackageReference Include="Avalonia.Desktop" Version="{Avalonia}" />
                <PackageReference Include="Avalonia.Themes.Fluent" Version="{Avalonia}" />
                <PackageReference Include="Avalonia.Headless" Version="{Avalonia}" />
              </ItemGroup>
              <ItemGroup>

            """);
        for (var project = 0; project < Projects - 1; project++)
            text.Append($"    <ProjectReference Include=\"../{Name(project)}/{Name(project)}.csproj\" />\n");
        write("App/large.csproj", text.Append("  </ItemGroup>\n</Project>\n").ToString());
        write("App/App.axaml", """
            <Application xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Class="App.DesktopApp" RequestedThemeVariant="Light">
              <Application.Styles><FluentTheme /></Application.Styles>
            </Application>

            """);
        var pages = string.Join("\n", Enumerable.Range(Projects - 1 - Views, Views).Select(project => $"        pages.Items.Add(new TabItem {{ Header = \"{Name(project)}\", Content = new {Name(project)}.Page {{ DataContext = new {Name(project)}.Clients01ViewModel() }} }});"));
        var sums = string.Join("\n", Enumerable.Range(0, Projects - 1).Select(project => $"        yield return (\"{Name(project)}\", {Name(project)}.Everything.Sum({project % 5 + 1}));"));
        write("App/PlainText.cs", """
            using Avalonia;
            using Avalonia.Media;
            using Avalonia.Media.TextFormatting;
            using Avalonia.Platform;

            namespace App;

            // Ширина букв одинаковая: без экрана важно, что разметка работает, а не как выглядит текст. Библиотека HarfBuzz тогда не нужна.
            internal sealed class PlainText : ITextShaperImpl
            {
                public static void Use() => AvaloniaLocator.CurrentMutable.Bind<ITextShaperImpl>().ToConstant(new PlainText());

                public ShapedBuffer ShapeText(ReadOnlyMemory<char> text, TextShaperOptions options)
                {
                    var shaped = new ShapedBuffer(text, text.Length, options.GlyphTypeface, options.FontRenderingEmSize, options.BidiLevel);
                    for (var i = 0; i < shaped.Length; i++)
                        shaped[i] = new GlyphInfo(1, i, options.FontRenderingEmSize / 2, default);
                    return shaped;
                }

                public ITextShaperTypeface CreateTypeface(GlyphTypeface glyphTypeface) => new Typeface();

                private sealed class Typeface : ITextShaperTypeface { public void Dispose() { } }
            }

            """);
        write("App/Program.cs", $$"""
            using Avalonia;
            using Avalonia.Controls;
            using Avalonia.Headless;
            using Avalonia.Markup.Xaml;
            using Avalonia.Threading;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;

            namespace App;

            public class DesktopApp : Application
            {
                public override void Initialize() => AvaloniaXamlLoader.Load(this);
            }

            public static class Program
            {
                // С --probe окно без экрана, и программа сама спрашивает свой сервер: так её проверяют там, где экрана нет.
                [STAThread]
                public static int Main(string[] args)
                {
                    var probe = args.Contains("--probe");
                    var builder = AppBuilder.Configure<DesktopApp>();
                    builder = probe ? builder.UseHeadless(new AvaloniaHeadlessPlatformOptions()).UseTextShapingSubsystem(PlainText.Use, "Plain") : builder.UsePlatformDetect();
                    builder.SetupWithoutStarting();
                    var pages = Pages();
                    var window = new Window { Title = "Large", Width = 900, Height = 600, Content = pages };
                    window.Show();
                    for (var page = 0; page < pages.Items.Count; page++)
                    {
                        pages.SelectedIndex = page;
                        Dispatcher.UIThread.RunJobs();
                        Console.WriteLine("window " + ((TabItem)pages.Items[page]!).Header + " " + ((Control)pages.SelectedContent!).Bounds.Width);
                    }
                    var web = WebApplication.CreateSlimBuilder();
                    var server = web.Build();
                    server.Urls.Add("http://127.0.0.1:0");
                    server.MapGet("/sum", (RequestDelegate)(context => context.Response.WriteAsync(string.Join('\n', Sums().Select(sum => sum.Name + " " + sum.Value)))));
                    server.StartAsync().GetAwaiter().GetResult();
                    if (!probe)
                    {
                        window.Closed += (_, _) => Dispatcher.UIThread.BeginInvokeShutdown(DispatcherPriority.Normal);
                        Dispatcher.UIThread.MainLoop(CancellationToken.None);
                        return 0;
                    }
                    using var client = new HttpClient();
                    Console.WriteLine(Task.Run(() => client.GetStringAsync(server.Urls.First() + "/sum")).GetAwaiter().GetResult());
                    return 0;
                }

                private static TabControl Pages()
                {
                    var pages = new TabControl();
            {{pages}}
                    return pages;
                }

                private static IEnumerable<(string Name, int Value)> Sums()
                {
            {{sums}}
                }
            }

            """);
    }

    private static string Page(int project) => $$"""
        <UserControl xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" xmlns:models="using:{{Name(project)}}"
                     x:Class="{{Name(project)}}.Page" x:DataType="models:Clients01ViewModel">
          <DockPanel>
            <StackPanel DockPanel.Dock="Top" Orientation="Horizontal" Spacing="8">
              <TextBox Text="{Binding Filter}" Width="200" />
              <Button Content="Refresh" Command="{Binding Refresh}" />
              <TextBlock Text="{Binding Total, StringFormat='Total: {0}'}" />
            </StackPanel>
            <ListBox ItemsSource="{Binding Items}">
              <ListBox.ItemTemplate>
                <DataTemplate x:DataType="models:Clients01Item">
                  <StackPanel Orientation="Horizontal"><TextBlock Text="{Binding Name}" /><TextBlock Text="{Binding Price}" /></StackPanel>
                </DataTemplate>
              </ListBox.ItemTemplate>
            </ListBox>
          </DockPanel>
        </UserControl>

        """;

    // Один файл: запись, хранилище, служба и модель окна. Номера входят в числа и имена, поэтому тела не одинаковые.
    private static string Feature(int project, int file)
    {
        string name = $"{Words[file % Words.Length]}{file:00}";
        int seed = project * 100 + file;
        var uses = Uses(project);
        // Файл берёт такой же из другого проекта, где он точно есть.
        string? other = uses.Length > 0 ? $"{Name(uses[file % uses.Length])}.{Words[file % 8]}{file % 8:00}" : null;
        // Коллекции по структурам и перечислениям компилируются для каждого типа отдельно и дают больше всего кода. В настоящих программах их немного.
        string key = file % 8 == 0 ? name + "Key" : "string", group = file % 8 == 4 ? name + "State" : "string";
        string Key(string id) => file % 8 == 0 ? $"new({id}, \"region {seed % 9}\", {seed})" : $"$\"region {seed % 9} {{{id}}}\"";
        var text = new StringBuilder($$"""
            using System.Collections.ObjectModel;
            using System.ComponentModel;
            using System.Globalization;
            using System.Runtime.CompilerServices;
            using System.Text;
            using System.Windows.Input;

            namespace {{Name(project)}};

            public enum {{name}}State { New, Active, Paused, Closed }

            public sealed class {{name}}Item
            {
                public int Id { get; set; }
                public string Name { get; set; } = "";
                public decimal Price { get; set; }
                public {{name}}State State { get; set; }
                public DateTime Changed { get; set; }
                public List<string> Tags { get; } = [];

                public override string ToString() => $"{Id}: {Name} ({State})";
            }

            {{(file % 8 == 0 ? "public readonly record struct" : "public sealed record")}} {{name}}Key(int Id, string Region, long Version);

            public interface I{{name}}Source
            {
                {{name}}Item? Find(int id);
                IEnumerable<{{name}}Item> All();
                Task<int> SaveAsync({{name}}Item item, CancellationToken cancellation);
            }

            public sealed class {{name}}Store : I{{name}}Source
            {
                private readonly Dictionary<{{key}}, {{name}}Item> _items = [];
                private readonly Lock _lock = new();

                public {{name}}Item? Find(int id)
                {
                    lock (_lock)
                        return _items.TryGetValue({{Key("id")}}, out var item) ? item : null;
                }

                public IEnumerable<{{name}}Item> All()
                {
                    lock (_lock)
                        return [.. _items.Values];
                }

                public async Task<int> SaveAsync({{name}}Item item, CancellationToken cancellation)
                {
                    ArgumentNullException.ThrowIfNull(item);
                    if (item.Id < 0)
                        throw new ArgumentOutOfRangeException(nameof(item), "{{name}} {{seed}}");
                    await Task.Yield();
                    cancellation.ThrowIfCancellationRequested();
                    lock (_lock)
                        _items[{{Key("item.Id")}}] = item;
                    return _items.Count;
                }
            }

            public sealed class {{name}}Service(I{{name}}Source source)
            {
                public event EventHandler<{{name}}Item>? Changed;

                public int Weight({{name}}Item item)
                {
                    var total = {{seed + 7}};
                    foreach (var symbol in item.Name)
                        total = total * 31 + {{file}} + symbol;
                    return item.State switch
                    {
                        {{name}}State.New => total,
                        {{name}}State.Active => total ^ {{seed * 7 + 1}},
                        {{name}}State.Paused => total >> {{seed % 5 + 1}},
                        _ => -total,
                    };
                }

                public Dictionary<{{group}}, List<{{name}}Item>> Group(string filter) =>
                    source.All().Where(item => item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || item.Id % {{seed % 11 + 2}} == 0)
                        .OrderBy(item => item.Name, StringComparer.Ordinal).ThenByDescending(item => item.Price)
                        .GroupBy(item => {{(file % 8 == 4 ? "item.State" : "item.Name[..1]")}}).ToDictionary(group => group.Key, group => group.ToList());

                public string Describe({{name}}Item item)
                {
                    var text = new StringBuilder();
                    text.Append(CultureInfo.InvariantCulture, $"{item.Id} {item.Name} {item.Price:0.00}");
                    if (item.Tags.Count > {{seed % 4}})
                        text.Append(" [").AppendJoin(", ", item.Tags.Take({{seed % 6 + 1}})).Append(']');
                    try
                    {
                        text.Append(int.Parse(item.Name.AsSpan(0, Math.Min({{seed % 3 + 1}}, item.Name.Length)), CultureInfo.InvariantCulture));
                    }
                    catch (FormatException)
                    {
                        text.Append(" no number {{seed}}");
                    }
                    return text.ToString();
                }

                public async Task<int> LoadAsync(int count, CancellationToken cancellation = default)
                {
                    var saved = 0;
                    for (var i = 0; i < count; i++)
                    {
                        var item = new {{name}}Item { Id = i, Name = $"{i * {{seed % 13 + 1}}} {{name}}", Price = i * 1.{{seed % 90 + 10}}m, State = ({{name}}State)(i % 4) };
                        item.Tags.Add("tag " + i % {{seed % 5 + 2}});
                        saved = await source.SaveAsync(item, cancellation).ConfigureAwait(false);
                        Changed?.Invoke(this, item);
                    }
                    return saved;
                }

                public static int Sum(int count)
                {
                    var service = new {{name}}Service(new {{name}}Store());
                    var seen = 0;
                    service.Changed += (_, item) => seen += service.Weight(item) + service.Describe(item).Length;
                    var saved = service.LoadAsync(count).GetAwaiter().GetResult();
                    return saved + seen + service.Group("1").Sum(pair => {{(file % 8 == 4 ? "(int)pair.Key" : "pair.Key.Length")}} * pair.Value.Count){{(other is null ? "" : $" + {Linked(project, file, other)}")}};
                }
            {{(other is null ? "" : $$"""

                private static int Linked({{other}}Item item) => item.Id * {{seed % 17 + 1}} + new {{other}}Service(new {{other}}Store()).Weight(item);

            """)}}}

            public sealed class {{name}}ViewModel : INotifyPropertyChanged, ICommand
            {
                private readonly {{name}}Service _service = new(new {{name}}Store());
                private string _filter = "";
                private decimal _total;

                public {{name}}ViewModel() => Execute(null);

                public event PropertyChangedEventHandler? PropertyChanged;
                public event EventHandler? CanExecuteChanged { add { } remove { } }

                public ObservableCollection<{{name}}Item> Items { get; } = [];
                public ICommand Refresh => this;
                public string Filter { get => _filter; set => Set(ref _filter, value); }
                public decimal Total { get => _total; private set => Set(ref _total, value); }

                public bool CanExecute(object? parameter) => _filter.Length < {{seed % 40 + 60}};

                public void Execute(object? parameter)
                {
                    Items.Clear();
                    for (var i = 0; i < {{seed % 7 + 3}}; i++)
                        Items.Add(new() { Id = i, Name = "row " + i, Price = i * {{seed % 23 + 1}}, Changed = DateTime.UnixEpoch.AddDays(i) });
                    Total = Items.Where(item => _service.Weight(item) != {{seed}}).Sum(item => item.Price);
                }

                private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
                {
                    if (EqualityComparer<T>.Default.Equals(field, value))
                        return;
                    field = value;
                    PropertyChanged?.Invoke(this, new(name));
                }
            }

            """);
        return text.ToString();
    }

    private static string Linked(int project, int file, string other) => $"Linked(new {other}Item {{ Id = count, Name = \"{project} {file}\" }})";
}
