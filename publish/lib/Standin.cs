// Генератор открытой замены: ControlCatalog из Avalonia и порождённые проекты. Подключается через #:include.
// Всё детерминировано: одинаковые исходники дают одинаковые хеши, и замер можно повторить.

using System.Globalization;
using System.Text;

internal static class Standin
{
    public const string AvaloniaCommit = "627ae9ef921621e27e7aa58df2796fbadb50af88";
    public const string AvaloniaVersion = "11.3.22";
    public const string Rid = "linux-x64";

    /// <summary>Число порождённых библиотек и проектов с XAML. Вместе с каталогом Avalonia и служебными выходит 135 проектов.</summary>
    private const int Whole = 101, Views = 24, Layers = 7;
    private static int Libraries = Whole;
    /// <summary>Файлов в библиотеке. Подобрано так, чтобы всего было около 236 000 строк C#.</summary>
    private const int LibraryFiles = 11;

    /// <param name="libraries">Меньше или больше библиотек, чем у замены: так видно, как время растёт с размером.</param>
    public static void Create(string folder, int libraries = Whole)
    {
        Libraries = libraries;
        Host.Delete(folder);
        Directory.CreateDirectory(folder);
        Host.Copy(Host.At("publish/standin"), folder, "bin", "obj");
        Catalog(folder);
        foreach (var number in Enumerable.Range(0, Libraries))
            Library(folder, number);
        foreach (var number in Enumerable.Range(0, Views))
            View(folder, number);
        Program(folder);
        Solution(folder);
        void Git(params string[] arguments) => Host.Run("git", ["-C", folder, "-c", "user.name=standin", "-c", "user.email=standin@localhost", .. arguments],
            [("GIT_AUTHOR_DATE", "2026-01-01T00:00:00Z"), ("GIT_COMMITTER_DATE", "2026-01-01T00:00:00Z")]);
        Git("init", "-q", "-b", "main");
        Git("add", "-A");
        Git("commit", "-q", "-m", "Stand-in application");
    }

    public static string Describe(string folder)
    {
        var files = Host.Sources(folder).ToList();
        int Count(string extension) => files.Count(file => file.EndsWith(extension, StringComparison.Ordinal));
        return $"{Count(".csproj")} projects, {files.Where(file => file.EndsWith(".cs", StringComparison.Ordinal)).Sum(file => File.ReadLines(file).Count())} lines of C#, {Count(".axaml") + Count(".xaml")} XAML files";
    }

    /// <summary>Исходники ControlCatalog закреплённой версии: 67 настоящих файлов XAML.</summary>
    private static void Catalog(string folder)
    {
        var source = Host.At("artifacts/publish/src/avalonia-" + AvaloniaVersion);
        if (!File.Exists(source + ".ready"))
        {
            Host.Delete(source);
            Host.Run("git", ["init", "-q", source]);
            void Git(params string[] arguments) => Host.Run("git", ["-C", source, .. arguments]);
            Git("remote", "add", "origin", "https://github.com/AvaloniaUI/Avalonia");
            Git("sparse-checkout", "set", "--cone", "samples/ControlCatalog", "samples/SampleControls", "samples/MiniMvvm", "src/Avalonia.Base/Reactive");
            Git("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", AvaloniaCommit);
            Git("checkout", "-q", "FETCH_HEAD");
            File.WriteAllText(source + ".ready", "");
        }
        foreach (var name in new[] { "ControlCatalog", "MiniMvvm", "SampleControls" })
            Host.Copy(Path.Combine(source, "samples", name), Path.Combine(folder, "src", name), $"{name}.csproj", "ControlSamples.csproj");
        Host.Copy(Path.Combine(source, "src/Avalonia.Base/Reactive"), Path.Combine(folder, "src/MiniMvvm/Reactive"), "AnonymousObserver.cs");
        // Два места в каталоге обращаются к внутренностям Avalonia, пакет их не открывает.
        Replace(folder, "src/ControlCatalog/Pages/DialogsPage.xaml.cs", """
            return forceManaged 
                ? new ManagedStorageProvider(GetWindow()) // NOTE: In your production App use 'AppBuilder.UseManagedSystemDialogs()'
                : GetTopLevel().StorageProvider;
            """, "return GetTopLevel().StorageProvider;");
        Replace(folder, "src/ControlCatalog/ViewModels/PlatformInformationViewModel.cs", "var runtimeInfo = AvaloniaLocator.Current.GetService<IRuntimePlatform>()?.GetRuntimeInfo();",
            "(bool IsDesktop, bool IsMobile)? runtimeInfo = (true, false);");
        File.Copy(Path.Combine(source, "licence.md"), Path.Combine(folder, "src/ControlCatalog/licence.md"));
        Write(folder, "src/MiniMvvm/MiniMvvm.csproj", Project("<Nullable>disable</Nullable><NoWarn>$(NoWarn);CS8632</NoWarn>", ["Avalonia"], []));
        Write(folder, "src/SampleControls/ControlSamples.csproj", Project("<Nullable>disable</Nullable><AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>", ["Avalonia"], [], """
              <ItemGroup>
                <AvaloniaResource Include="**\*.xaml" />
              </ItemGroup>
            """));
        Write(folder, "src/ControlCatalog/ControlCatalog.csproj", Project("<AllowUnsafeBlocks>true</AllowUnsafeBlocks><AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault><NoWarn>$(NoWarn);CS0618;CS8622</NoWarn>",
            ["Avalonia", "Avalonia.Controls.ColorPicker", "Avalonia.Themes.Simple", "Avalonia.Themes.Fluent", "Avalonia.Fonts.Inter", "Avalonia.Skia"], ["MiniMvvm/MiniMvvm", "SampleControls/ControlSamples"], """
              <ItemGroup>
                <AvaloniaResource Include="**\*.xaml" />
                <AvaloniaResource Include="Assets\*" />
                <AvaloniaResource Include="Assets\Fonts\*" />
                <EmbeddedResource Include="Assets\Fonts\SourceSansPro-*.ttf" />
                <EmbeddedResource Include="Pages\teapot.bin" />
              </ItemGroup>
            """));
    }

    private static readonly string[][] Choice =
    [
        ["Serilog"], ["Microsoft.Extensions.Logging"], ["Markdig"], ["NodaTime"], ["Polly.Core"], ["YamlDotNet"], ["Microsoft.Extensions.Caching.Memory"], ["AngleSharp"], ["System.Reactive"], ["Google.Protobuf"],
        ["Microsoft.IO.RecyclableMemoryStream"], ["ZstdSharp.Port"], ["K4os.Compression.LZ4"], ["Superpower"], ["CsvHelper"], ["FluentValidation"], ["Humanizer.Core"], ["Microsoft.Extensions.Http"], ["Spectre.Console"], ["Serilog.Sinks.File", "Serilog"],
    ];

    private static readonly string[] Nouns = ["Order", "Invoice", "Track", "Session", "Report", "Folder", "Device", "Channel", "Snapshot", "Ledger", "Route", "Ticket", "Asset", "Profile"];

    public static string LibraryName(int number) => number == 0 ? "App.Core" : $"App.Part{number:00}";

    private static int LayerOf(int number) => number == 0 ? 0 : 1 + (number - 1) * Layers / (Libraries - 1);

    private static void Library(string folder, int number)
    {
        var name = LibraryName(number);
        var random = new Random(number);
        // Каждый ссылается на App.Core и на несколько проектов слоем ниже: правка App.Core видна почти всем, правка последнего слоя — только программе.
        int[] below = [.. Enumerable.Range(1, Libraries - 1).Where(other => LayerOf(other) == LayerOf(number) - 1).OrderBy(_ => random.Next()).Take(3).Order()];
        int[] references = number == 0 ? [] : [0, .. below];
        var isData = number % 9 == 1;
        Write(folder, $"src/{name}/{name}.csproj", Project("", number == 0 ? [] : [.. Choice[number % Choice.Length], .. isData ? new[] { "Microsoft.Data.Sqlite" } : []], [.. references.Select(other => $"{LibraryName(other)}/{LibraryName(other)}")]));
        foreach (var file in Enumerable.Range(0, LibraryFiles))
            Write(folder, $"src/{name}/{Nouns[file]}Service.cs", Service(name, number, file, references, random));
        Write(folder, $"src/{name}/Module.cs", $$"""
            using App.Core;

            namespace {{name}};

            /// <summary>Entry of the module.</summary>
            public static class Module
            {
                /// <summary>Uses everything that the module contains.</summary>
                public static long Run(int seed)
                {
                    long total = seed;
            {{string.Join('\n', Enumerable.Range(0, LibraryFiles).Select(file => $"        total = Mix.Step(total, new {Nouns[file]}Service().Run(seed + {file}));"))}}
                    return total;
                }
            }

            """);
        if (number == 0)
            Write(folder, $"src/{name}/Mix.cs", """
                namespace App.Core;

                /// <summary>Folds numbers into one, so that a check sees every part.</summary>
                public static class Mix
                {
                    /// <summary>One step.</summary>
                    public static long Step(long total, long value)
                    {
                        unchecked
                        {
                            long mixed = total * 31 + value;
                            for (int round = 0; round < 3; round++)
                                mixed = (mixed ^ (mixed >> 17)) * 1_000_003;
                            return mixed;
                        }
                    }
                }

                /// <summary>Asks the generator for a text description.</summary>
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class DescribedAttribute : System.Attribute;

                """);
    }

    private static string Service(string name, int number, int file, int[] references, Random random)
    {
        var noun = Nouns[file];
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');
        var isJson = file % 7 == 3;
        Line("using System;\nusing System.Collections.Generic;\nusing System.Linq;\nusing System.Text;\nusing System.Threading.Tasks;");
        if (isJson)
            Line("using System.Text.Json;\nusing System.Text.Json.Serialization;");
        Line("using App.Core;");
        Line();
        Line($"namespace {name};");
        Line();
        Line($"/// <summary>State of {noun}.</summary>");
        Line($"public enum {noun}State {{ Unknown, Created, Running, Paused, Finished }}");
        Line();
        Line($"/// <summary>One {noun}.</summary>");
        Line($"public sealed record {noun}Item(int Id, string Name, double Weight, {noun}State State);");
        Line();
        Line($"/// <summary>Reads {noun}.</summary>");
        Line($"public interface I{noun}Source");
        Line("{");
        Line($"    /// <summary>All items.</summary>");
        Line($"    IEnumerable<{noun}Item> Items(int count);");
        Line("}");
        Line();
        if (isJson)
        {
            Line($"[JsonSerializable(typeof({noun}Item))]\n[JsonSerializable(typeof(List<{noun}Item>))]\ninternal sealed partial class {noun}Json : JsonSerializerContext;");
            Line();
        }
        Line($"/// <summary>Works on {noun}.</summary>");
        Line("[Described]");
        Line($"public sealed partial class {noun}Service : I{noun}Source");
        Line("{");
        Line($"    private readonly Dictionary<int, {noun}Item> _items = [];");
        Line($"    private readonly List<string> _log = [];");
        Line();
        Line($"    /// <summary>Raised after a change.</summary>");
        Line($"    public event EventHandler<{noun}Item>? Changed;");
        Line();
        Line($"    /// <inheritdoc/>");
        Line($"    public IEnumerable<{noun}Item> Items(int count)");
        Line("    {");
        Line("        for (int i = 0; i < count; i++)");
        Line($"            yield return new {noun}Item(i, $\"{noun.ToLowerInvariant()}-{{i}}\", i * {random.Next(1, 99)}.{random.Next(1, 9)}, ({noun}State)(i % 5));");
        Line("    }");
        const int methods = 9;
        foreach (var method in Enumerable.Range(0, methods))
        {
            Line();
            Line($"    /// <summary>Step {method}.</summary>");
            int a = random.Next(2, 97), b = random.Next(3, 1000);
            switch ((method + file) % 9)
            {
                case 0:
                    Line($"    public long Step{method}(int seed)\n    {{\n        long total = seed;\n        foreach (var group in Items({a % 13 + 3}).GroupBy(item => item.State).OrderBy(group => group.Key))\n        {{\n            var weights = group.Select(item => item.Weight).ToList();\n            total = Mix.Step(total, (long)weights.Sum() + group.Count() * {b});\n        }}\n        return total;\n    }}");
                    break;
                case 1:
                    Line($"    public long Step{method}(int seed)\n    {{\n        var text = new StringBuilder();\n        foreach (var item in Items({a % 7 + 2}))\n        {{\n            _items[item.Id] = item with {{ Name = item.Name.ToUpperInvariant() }};\n            text.Append(item.Name).Append(':').Append(item.Id + {b}).Append(';');\n            Changed?.Invoke(this, item);\n        }}\n        _log.Add(text.ToString());\n        return text.Length + seed;\n    }}");
                    break;
                case 2:
                    Line($"    public long Step{method}(int seed) => Math.Abs(seed % 6) switch\n    {{\n        0 => {b},\n        1 => {a} * seed,\n        2 when _items.Count > {a % 5} => _items.Count,\n        3 => {b} - seed,\n        4 => Step{(method + 1) % methods}Core(seed, {a}),\n        _ => -{a},\n    }};\n\n    private static long Step{(method + 1) % methods}Core(int seed, int factor)\n    {{\n        long value = 1;\n        for (int i = 1; i <= Math.Abs(seed % 12) + 1; i++)\n            value = checked(value % 1_000_000 * factor + i);\n        return value;\n    }}");
                    break;
                case 3:
                    Line($"    public long Step{method}(int seed)\n    {{\n        try\n        {{\n            return Load{method}Async(seed).GetAwaiter().GetResult();\n        }}\n        catch (InvalidOperationException error) when (error.Message.Length > {a})\n        {{\n            _log.Add(error.Message);\n            return -1;\n        }}\n    }}\n\n    private async Task<long> Load{method}Async(int seed)\n    {{\n        long total = 0;\n        foreach (var item in Items({a % 9 + 1}))\n        {{\n            await Task.CompletedTask;\n            total += item.Id * {b} + seed;\n        }}\n        return total;\n    }}");
                    break;
                case 4:
                    Line($"    public long Step{method}(int seed)\n    {{\n        Func<int, long> pick = value => (long)value * {a} + _items.Count;\n        var numbers = Enumerable.Range(seed, {a % 11 + 4}).Where(value => value % {a % 4 + 2} != 0).Select(pick).ToArray();\n        Array.Sort(numbers, (left, right) => right.CompareTo(left));\n        return numbers.Aggregate({b}L, Mix.Step);\n    }}");
                    break;
                case 5:
                    Line($"    public long Step{method}(int seed)\n    {{\n        var known = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);\n        for (int i = 0; i < {a % 17 + 3}; i++)\n        {{\n            string key = \"k\" + i % {a % 5 + 2};\n            if (!known.TryGetValue(key, out var list))\n                known[key] = list = [];\n            list.Add(i ^ seed);\n        }}\n        return known.Sum(pair => pair.Key.Length + pair.Value.Count * (long){b});\n    }}");
                    break;
                case 6 when isJson:
                    Line($"    public long Step{method}(int seed)\n    {{\n        var list = Items({a % 5 + 1}).ToList();\n        string json = JsonSerializer.Serialize(list, {noun}Json.Default.List{noun}Item);\n        var back = JsonSerializer.Deserialize(json, {noun}Json.Default.List{noun}Item);\n        return json.Length + (back?.Count ?? 0) + seed;\n    }}");
                    break;
                case 6:
                    Line($"    public long Step{method}(int seed)\n    {{\n        ReadOnlySpan<char> text = \"{noun} {b} of {a}\";\n        int digits = 0;\n        foreach (char c in text)\n        {{\n            if (char.IsAsciiDigit(c))\n                digits = digits * 10 + (c - '0');\n        }}\n        return digits + seed;\n    }}");
                    break;
                case 7 when references.Length > 0:
                    var other = references[random.Next(references.Length)];
                    var its = Nouns[random.Next(LibraryFiles)];
                    Line($"    public long Step{method}(int seed)\n    {{\n        var source = new {LibraryName(other)}.{its}Service();\n        long total = source.Items({a % 6 + 1}).Count(item => item.Weight > {a});\n        return total * {b} + source.Describe().Length + seed;\n    }}");
                    break;
                default:
                    Line($"    public long Step{method}(int seed)\n    {{\n        (int Low, int High) range = (seed % {a}, seed % {a} + {b});\n        long total = 0;\n        for (int i = range.Low; i < range.High; i += {a})\n            total += i % 2 == 0 ? i : -i;\n        return total;\n    }}");
                    break;
            }
        }
        Line();
        Line("    /// <summary>All steps.</summary>");
        Line("    public long Run(int seed)\n    {\n        long total = Describe().Length;");
        foreach (var method in Enumerable.Range(0, methods))
            Line($"        total = Mix.Step(total, Step{method}(seed + {method}));");
        Line("        return Mix.Step(total, _log.Count);\n    }");
        Line("}");
        return text.ToString();
    }

    public static string ViewName(int number) => $"App.View{number:00}";

    private static void View(string folder, int number)
    {
        var name = ViewName(number);
        int[] uses = [0, 1 + number * 4 % (Libraries - 1), 2 + number * 4 % (Libraries - 2)];
        Write(folder, $"src/{name}/{name}.csproj", Project("<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>", ["Avalonia", "Avalonia.Themes.Fluent", "CommunityToolkit.Mvvm", "Avalonia.Controls.DataGrid"],
            [.. uses.Distinct().Select(other => $"{LibraryName(other)}/{LibraryName(other)}")]));
        // У двух последних проектов по одному файлу: всего 114 вместе с каталогом.
        foreach (var page in Enumerable.Range(0, number >= Views - 2 ? 1 : 2))
        {
            var noun = Nouns[(number + page * 5) % LibraryFiles];
            var type = $"{noun}View{page}";
            Write(folder, $"src/{name}/{type}.axaml", $$"""
                <UserControl xmlns="https://github.com/avaloniaui"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             xmlns:local="using:{{name}}"
                             x:DataType="local:{{type}}Model"
                             x:Class="{{name}}.{{type}}">
                  <UserControl.Styles>
                    <Style Selector="TextBlock.title">
                      <Setter Property="FontSize" Value="{{16 + number % 5}}" />
                      <Setter Property="FontWeight" Value="SemiBold" />
                    </Style>
                  </UserControl.Styles>
                  <Grid RowDefinitions="Auto,Auto,*,Auto" ColumnDefinitions="Auto,*" Margin="{{8 + number}}">
                    <TextBlock Name="Title" Classes="title" Text="{Binding Title}" Grid.ColumnSpan="2" />
                    <TextBlock Text="Filter" Grid.Row="1" />
                    <TextBox Text="{Binding Filter}" Grid.Row="1" Grid.Column="1" />
                    <ListBox ItemsSource="{Binding Rows}" Grid.Row="2" Grid.ColumnSpan="2">
                      <ListBox.ItemTemplate>
                        <DataTemplate x:DataType="local:{{type}}Row">
                          <StackPanel Orientation="Horizontal" Spacing="{{4 + page}}">
                            <TextBlock Text="{Binding Name}" />
                            <ProgressBar Value="{Binding Share}" Maximum="1" Width="120" />
                            <CheckBox IsChecked="{Binding IsChosen}" />
                          </StackPanel>
                        </DataTemplate>
                      </ListBox.ItemTemplate>
                    </ListBox>
                    <StackPanel Orientation="Horizontal" Grid.Row="3" Grid.ColumnSpan="2">
                      <Button Content="Refresh" Command="{Binding RefreshCommand}" />
                      <TextBlock Text="{Binding Rows.Count, StringFormat='{}{0} rows'}" />
                    </StackPanel>
                  </Grid>
                </UserControl>

                """);
            Write(folder, $"src/{name}/{type}.axaml.cs", $$"""
                using System;
                using System.Collections.ObjectModel;
                using System.Linq;
                using App.Core;
                using Avalonia.Controls;
                using CommunityToolkit.Mvvm.ComponentModel;
                using CommunityToolkit.Mvvm.Input;

                namespace {{name}};

                /// <summary>One line of the list.</summary>
                public sealed partial class {{type}}Row : ObservableObject
                {
                    [ObservableProperty]
                    private bool _isChosen;

                    /// <summary>Name.</summary>
                    public required string Name { get; init; }

                    /// <summary>From 0 to 1.</summary>
                    public double Share { get; init; }
                }

                /// <summary>What the view shows.</summary>
                public sealed partial class {{type}}Model : ObservableObject
                {
                    [ObservableProperty]
                    private string _title = "{{noun}} {{number}}";

                    [ObservableProperty]
                    private string _filter = "";

                    /// <summary>Lines.</summary>
                    public ObservableCollection<{{type}}Row> Rows { get; } = [];

                    [RelayCommand]
                    private void Refresh()
                    {
                        Rows.Clear();
                        var source = new {{LibraryName(uses[1 + page % 2])}}.{{noun}}Service();
                        foreach (var item in source.Items({{5 + number}}).Where(item => item.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)))
                            Rows.Add(new {{type}}Row { Name = item.Name, Share = Math.Clamp(item.Weight / 100, 0, 1) });
                    }
                }

                /// <summary>View of {{noun}}.</summary>
                public partial class {{type}} : UserControl
                {
                    /// <summary>With its own model.</summary>
                    public {{type}}()
                    {
                        InitializeComponent();
                        DataContext = new {{type}}Model();
                    }

                    /// <summary>Fills the list and says what is on the screen.</summary>
                    public string Check()
                    {
                        var model = ({{type}}Model)DataContext!;
                        model.RefreshCommand.Execute(null);
                        return $"{Title.Text} {model.Rows.Count} {Mix.Step({{number}}, model.Rows.Count)}";
                    }
                }

                """);
        }
        foreach (var file in Enumerable.Range(0, 5))
            Write(folder, $"src/{name}/{Nouns[file]}Service.cs", Service(name, 500 + number, file, [0], new Random(500 + number * 10 + file)));
    }

    /// <summary>Списки модулей и страниц главной программы. Остальные её файлы лежат в publish/standin.</summary>
    private static void Program(string folder)
    {
        var views = Enumerable.Range(0, Views).SelectMany(number => Enumerable.Range(0, number >= Views - 2 ? 1 : 2).Select(page => $"{ViewName(number)}.{Nouns[(number + page * 5) % LibraryFiles]}View{page}"));
        Write(folder, "src/App/Parts.cs", $$"""
            using System;
            using System.Collections.Generic;

            namespace App;

            internal static class Parts
            {
                public static readonly (string Name, Func<int, long> Run)[] Modules =
                [
            {{string.Join('\n', Enumerable.Range(0, Libraries).Select(number => $"        (\"{LibraryName(number)}\", {LibraryName(number)}.Module.Run),"))}}
                ];

                public static IEnumerable<string> Views()
                {
            {{string.Join('\n', views.Select(view => $"        yield return new global::{view}().Check();"))}}
                }
            }

            """);
        var references = Enumerable.Range(0, Libraries).Select(LibraryName).Concat(Enumerable.Range(0, Views).Select(ViewName)).Select(name => $"{name}/{name}").Concat(["ControlCatalog/ControlCatalog", "App.Web/App.Web", "App.Native/App.Native"]);
        var project = Path.Combine(folder, "src/App/App.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("<!-- references -->", string.Join("\n    ", references.Select(name => $"<ProjectReference Include=\"../{name}.csproj\" />")), StringComparison.Ordinal));
    }

    private static void Solution(string folder)
    {
        var projects = Host.Files(folder).Where(file => file.EndsWith(".csproj", StringComparison.Ordinal)).Select(file => Host.Slashes(Path.GetRelativePath(folder, file))).Order(StringComparer.Ordinal);
        Write(folder, "App.slnx", "<Solution>\n" + string.Concat(projects.Select(name => $"  <Project Path=\"{name}\" />\n")) + "</Solution>\n");
    }

    private static string Project(string properties, string[] packages, string[] references, string more = "") => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <GenerateDocumentationFile>false</GenerateDocumentationFile>{properties}
          </PropertyGroup>
          <ItemGroup>
        {string.Concat(packages.Select(name => $"    <PackageReference Include=\"{name}\" />\n"))}{string.Concat(references.Select(name => $"    <ProjectReference Include=\"../{name}.csproj\" />\n"))}  </ItemGroup>
        {more}
        </Project>

        """;

    private static void Replace(string folder, string name, string from, string to)
    {
        var file = Path.Combine(folder, name);
        string Lines(string text) => string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()));
        var text = Lines(File.ReadAllText(file));
        File.WriteAllText(file, text.Contains(Lines(from), StringComparison.Ordinal) ? text.Replace(Lines(from), to, StringComparison.Ordinal) : throw new Refusal($"{name}: нет текста для правки"));
    }

    private static void Write(string folder, string name, string text)
    {
        var file = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }
}
