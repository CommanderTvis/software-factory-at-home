// Правки Kotlin для сверки движка: те, что меняют чужие файлы (константа, inline, выведенный тип), новые, удалённые и переехавшие файлы,
// параметры компилятора, версии библиотек. Половину шагов делает новый worktree, у которого есть только состояния соседей.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>Что у проекта можно менять кроме исходников. Всё необязательно.</summary>
internal sealed record Extra(string? Java, string? Script, string? Option, string? Library, string? From, string? To, string? Annotated, string? AnnotatedFile, Dictionary<string, string> Environment, bool Probe, string? Android, string? Edits)
{
    public static Extra Of(JsonNode? node) => new((string?)node?["java"], (string?)node?["script"], (string?)node?["option"], (string?)node?["library"], (string?)node?["from"], (string?)node?["to"],
        (string?)node?["annotated"], (string?)node?["annotatedFile"], node?["environment"]?.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!) ?? [], (bool?)node?["probe"] ?? true, (string?)node?["android"], (string?)node?["edits"]);
}

/// <summary>Шаг и то, откуда в нём начали инкрементальные задачи.</summary>
internal sealed record Started(Step Step, int Base, int Own, int Whole, int Refused, string Why)
{
    public const string Header = Step.Header + "\tfrom_base\tfrom_own\twhole\trefused\twhy";
    public override string ToString() => $"{Step}\t{Base}\t{Own}\t{Whole}\t{Refused}\t{Why}";
}

internal static class KotlinCheck
{
    public const string Subjects = "gradle/engine/kotlin/verify.json";
    public const string Planted = "gradle/engine/kotlin/bugs.json";

    public static void Run(string[] names, string[] bugs, bool plant, int steps, int seed, string? folder, string[] code)
    {
        var target = Directory.CreateDirectory(folder ?? Host.At("gradle/engine/kotlin/results")).FullName;
        code = [.. code, "gradle/engine/kotlin/lib", Subjects, Planted, "gradle/engine/kotlin/sample", "gradle/engine/kotlin/plugins", "gradle/engine/kotlin/older"];
        if (folder is null && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
            throw new Refusal($"сверку на незакоммиченном коде не повторить:\n{changed}");
        var all = JsonNode.Parse(File.ReadAllText(Host.At(Subjects)))!.AsObject();
        var subjects = Subject.All(Subjects);
        if (names.Except(subjects.Select(s => s.Name)).FirstOrDefault() is { } unknown)
            throw new Refusal($"нет проекта {unknown}");
        if (plant)
        {
            Find(all, subjects, bugs, Path.Combine(target, "bugs.tsv"));
            if (folder is null)
                Provenance.Write([Path.Combine(target, "bugs.tsv")], "mise run gradle:kotlin:verify -- --bugs", [.. new[] { "kotlin-traps", "plugins" }.Select(n => (n, subjects.Single(s => s.Name == n).Source))], [("gradle", Pins.GradleVersion)], code);
            return;
        }
        var wrong = 0;
        foreach (var subject in subjects.Where(s => names.Length == 0 || names.Contains(s.Name)))
        {
            var extra = Extra.Of(all[subject.Name]);
            foreach (var (name, value) in extra.Environment)
                Environment.SetEnvironmentVariable(name, value.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            var file = Path.Combine(target, $"verify.{subject.Name}.tsv");
            using var series = new Series(subject, Pins.Engine);
            File.WriteAllText(file, Started.Header + "\n");
            foreach (var row in subject.Name == "kotlin-traps" ? series.KotlinTraps() : extra.Edits is { } edits ? series.KotlinEdits(edits) : series.Kotlin(extra, steps, seed))
            {
                File.AppendAllText(file, row + "\n");
                Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
                wrong += row.Step.Difference == "" ? 0 : 1;
            }
            if (folder is null)
                Provenance.Write([file], $"mise run gradle:kotlin:verify -- --subject {subject.Name} --steps {steps} --seed {seed}", [(subject.Name, subject.Source)],
                    [("gradle", Pins.GradleVersion), ("tasks", string.Join(' ', subject.Tasks)), ("steps", $"{steps}"), ("seed", $"{seed}")], code);
        }
        if (wrong > 0)
            throw new Refusal($"расхождений: {wrong}");
        Console.WriteLine("расхождений нет");
    }

    private static void Find(JsonObject all, Subject[] subjects, string[] names, string target)
    {
        List<string> rows = ["bug\twhat\tfound_at\tdifference"];
        foreach (var (name, bug) in JsonNode.Parse(File.ReadAllText(Host.At(Planted)))!.AsObject().Where(b => names.Length == 0 || names.Contains(b.Key)))
        {
            Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "bug", name, Planted]);
            var subject = subjects.Single(s => s.Name == ((string?)bug!["subject"] ?? "kotlin-traps"));
            using var series = new Series(subject, Pins.Engine + "-bug") { Only = (string?)bug!["at"] };
            var found = (Extra.Of(all[subject.Name]).Edits is { } edits ? series.KotlinEdits(edits) : series.KotlinTraps()).FirstOrDefault(row => row.Step.Difference != "")?.Step;
            rows.Add($"{name}\t{bug!["what"]}\t{found?.Action ?? "-"}\t{found?.Difference ?? "NOT FOUND"}");
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {rows[^1]}");
        }
        File.WriteAllLines(target, rows);
        if (rows.Any(r => r.EndsWith("NOT FOUND", StringComparison.Ordinal)))
            throw new Refusal("сверка заметила не все ошибки");
    }
}

internal sealed partial class Series
{
    private int read;

    /// <summary>Из постоянной части собирать только первую сборку и шаг с таким названием: посаженной ошибке хватает его. Остальные шаги пусты.</summary>
    public string? Only { get; init; }

    /// <summary>Папка движка внутри SFAH_HOME: по одной на версию движка, здесь она одна.</summary>
    private string? Shelf => Directory.Exists(Path.Combine(home, "gradle")) ? Directory.GetDirectories(Path.Combine(home, "gradle")).SingleOrDefault(d => File.Exists(Path.Combine(d, "incremental.tsv"))) : null;

    private string[][] Journal()
    {
        var file = Path.Combine(Shelf ?? home, "incremental.tsv");
        string[] all = File.Exists(file) ? File.ReadAllLines(file) : [];
        var fresh = all.Skip(read).Select(l => l.Split('\t')).ToArray();
        read = all.Length;
        return fresh;
    }

    private static readonly Started Skipped = new(new Step("", 0, "", "", 0, 0, 0, 0, "", 0, 0, 0, 0, 0, 0, ""), 0, 0, 0, 0, "");

    /// <param name="based">Задачи, которые обязаны начать с чужого состояния: иначе ошибка в нём осталась бы незаметной.</param>
    private Started Compare(string place, string action, params string[] based)
    {
        if (Only is not null && this.step > 0 && !action.EndsWith(Only, StringComparison.Ordinal))
            return Skipped;
        // Чужие строки до этого шага уже прочитаны.
        Journal();
        var step = Check(place, action);
        var rows = Journal();
        int Count(params string[] kinds) => rows.Count(r => kinds.Contains(r[2]));
        if (step.Difference == "" && based.FirstOrDefault(t => !rows.Any(r => r[1] == t && r[2] == "base")) is { } missing)
            step = step with { Difference = $"{missing} did not start from the state of another worktree" };
        if (step.Difference == "" && action.EndsWith("damaged", StringComparison.Ordinal) && Count("damaged") == 0)
            step = step with { Difference = "the damage is not noticed" };
        return new(step, Count("base"), Count("own"), Count("whole", "damaged"), Count("refused"),
            string.Join("; ", rows.Where(r => r[2] is "whole" or "refused" or "damaged" or "not stored" or "no local state").Select(r => $"{r[1]}: {r[4]}").Distinct().Take(6)));
    }

    /// <summary>Новый worktree: ни итогов, ни истории, только исходники.</summary>
    private void Renew(string place, string from)
    {
        Reset(place);
        if (place != from)
            Same(from, place);
    }

    /// <summary>Свои файлы внутри модуля проекта. Значения меняются, а остальные файлы от них зависят.</summary>
    private sealed record Probe(int Constant = 1, int Inline = 1, int Scale = 2, int Parameters = 0, int Sides = 0, int Colors = 2, int Java = 1, int Fields = 1, bool Far = true, bool FarMoved = false, bool Extra = false);

    private static readonly string[] SideTypes = ["3", "3L", "\"3\"", "listOf(3)"];

    private void Plant(string place, Probe probe, Extra extra)
    {
        if (!extra.Probe)
            return;
        var folder = Path.Combine(At(place), Path.GetDirectoryName(subject.Edit)!);
        var package = Regex.Match(File.ReadAllText(Path.Combine(At("main"), subject.Edit)), @"^package\s+([\w.`]+)", RegexOptions.Multiline).Groups[1].Value;
        void Put(string name, string? text, string? into = null)
        {
            var path = Path.Combine(into ?? folder, name);
            if (text is null)
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path) || File.ReadAllText(path) != text)
                    File.WriteAllText(path, text);
            }
        }
        var parameters = string.Concat(Enumerable.Range(0, probe.Parameters).Select(i => $", extra{i}: Int = {i}"));
        Put("SfahBase.kt", $$"""
            package {{package}}

            public const val SFAH_LIMIT: Int = {{probe.Constant}}

            @Suppress("NOTHING_TO_INLINE")
            public inline fun sfahTwice(value: Int): Int = value + value + {{probe.Inline}}

            public fun sfahScale(value: Int{{parameters}}): Int = value * {{probe.Scale}}

            public enum class SfahColor { {{string.Join(", ", Enumerable.Range(0, probe.Colors).Select(i => $"C{i}"))}} }
            """ + "\n");
        // Тип свойства выведен: его перемена видна только через сигнатуру.
        Put("SfahShape.kt", $"package {package}\n\ninternal open class SfahShape {{\n    open val sides get() = {SideTypes[probe.Sides]}\n}}\n");
        Put("SfahUse.kt", $$"""
            package {{package}}

            internal class SfahUse {
                fun limit() = SFAH_LIMIT

                fun two() = sfahTwice(1)

                fun scaled() = sfahScale(3)

                fun sides() = SfahShape().sides

                fun color(color: SfahColor) = color.ordinal + SfahColor.entries.size
            }
            """ + "\n");
        var far = $"package {package}\n\ninternal class SfahFar {{\n    fun text() = SfahUse().sides().toString() + SfahUse().limit()\n}}\n";
        Put("SfahFar.kt", probe.Far && !probe.FarMoved ? far : null);
        Put("SfahFar.kt", probe.Far && probe.FarMoved ? far : null, Path.Combine(folder, "sfahmoved"));
        Put("SfahExtra.kt", probe.Extra ? $"package {package}\n\ninternal class SfahExtra {{\n    fun limit() = SFAH_LIMIT\n}}\n" : null);
        if (extra.Java is { } java)
        {
            var into = Path.Combine(At(place), java, package.Replace('.', '/'));
            Put("SfahSteps.java", $"package {package};\n\npublic class SfahSteps {{\n    public static final int STEP = {probe.Java};\n\n    public int limit() {{\n        return SfahBaseKt.SFAH_LIMIT + SfahBaseKt.sfahScale(1{string.Concat(Enumerable.Range(0, probe.Parameters).Select(_ => ", 0"))});\n    }}\n}}\n", into);
            Put("SfahReads.kt", $"package {package}\n\ninternal class SfahReads {{\n    fun step() = SfahSteps.STEP\n}}\n");
        }
        if (extra.Annotated is { } annotated)
            Put(extra.AnnotatedFile!, annotated.Replace("{package}", package).Replace("{fields}", string.Join(", ", Enumerable.Range(0, probe.Fields).Select(i => $"val field{i}: Int"))));
    }

    [GeneratedRegex(@"^(?<space> *)(?:(?:public|private|internal|override|protected|open) )*fun [^={]*\)(?:: [\w<>?.]+)? \{$", RegexOptions.Multiline)]
    private static partial Regex Function { get; }

    public IEnumerable<Started> Kotlin(Extra extra, int steps, int seed)
    {
        var random = new System.Random(seed);
        var module = subject.Edit[..subject.Edit.IndexOf("src/", StringComparison.Ordinal)];
        sources = [.. Host.Output("git", "-C", At("main"), "ls-files", "--", module + "src").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => Path.GetExtension(f) == ".kt" && !Regex.IsMatch(f, @"/src/\w*[tT]est\w*/") && Function.IsMatch(File.ReadAllText(Path.Combine(At("main"), f))))];
        var probes = Places.ToDictionary(p => p, _ => new Probe());
        foreach (var place in Places)
        {
            Reset(place);
            Plant(place, probes[place], extra);
        }
        var first = Compare("feature", "first build");
        yield return first;
        if (first.Step.Exit != 0)
            throw new Refusal($"{subject.Name}: первая сборка не удалась и у стока, сверять нечего\n{lastFailure}");
        Settle(60);
        if (extra.Android is { } space)
        {
            foreach (var row in Android(space))
                yield return row;
            foreach (var place in Places)
                Plant(place, probes[place], extra);
        }
        for (var i = 0; i < steps; i++)
        {
            Pause();
            var place = Places[random.Next(Places.Length)];
            var action = "";
            if (random.Next(2) == 0)
            {
                // Правки соседа — часть новой ветки, сверху ложится ещё одна.
                var from = Places[random.Next(Places.Length)];
                Renew(place, from);
                probes[place] = probes[from];
                action = $"new worktree with the files of {from}, ";
            }
            var probe = probes[place];
            string? script = null;
            switch (random.Next(extra.Probe ? 16 : 5))
            {
                case 0 or 1 when sources.Length > 0:
                    action += Body(place, sources[random.Next(sources.Length)], $"println(\"{seed}.{i}\")");
                    break;
                case 2 when extra.Option is not null:
                    script = Path.Combine(At(place), extra.Script!);
                    var option = "\n" + extra.Option + "\n";
                    var text = File.ReadAllText(script);
                    File.WriteAllText(script, text.EndsWith(option, StringComparison.Ordinal) ? text[..^option.Length] : text + option);
                    action += "a compiler option";
                    break;
                case 3 when extra.Library is not null:
                    script = Path.Combine(At(place), extra.Library);
                    var old = File.ReadAllText(script);
                    if (!old.Contains(extra.From!, StringComparison.Ordinal) && !old.Contains(extra.To!, StringComparison.Ordinal))
                        throw new Refusal($"{extra.Library}: нет «{extra.From}»");
                    File.WriteAllText(script, old.Contains(extra.From!, StringComparison.Ordinal) ? old.Replace(extra.From!, extra.To!) : old.Replace(extra.To!, extra.From!));
                    action += "the version of a library";
                    break;
                case 4 when sources.Length > 1:
                    // Ошибка типов в настоящем файле, следом обратная правка.
                    var file = sources[random.Next(sources.Length)];
                    var path = Path.Combine(At(place), file);
                    var before = File.ReadAllText(path);
                    Body(place, file, $"val sfahWrong: Int = \"{i}\"");
                    yield return Compare(place, $"{action}a type error in {file}");
                    File.WriteAllText(path, before);
                    action = "the error is taken back";
                    break;
                case 5 or 6: probe = probe with { Constant = probe.Constant + 1 }; action += "a constant"; break;
                case 7: probe = probe with { Inline = probe.Inline + 1 }; action += "the body of an inline function"; break;
                case 8: probe = probe with { Scale = probe.Scale + 1 }; action += "a body"; break;
                case 9: probe = probe with { Parameters = (probe.Parameters + 1) % 3 }; action += "a signature"; break;
                case 10: probe = probe with { Sides = (probe.Sides + 1) % SideTypes.Length }; action += "an inferred type"; break;
                case 11: probe = probe with { Colors = probe.Colors + 1 }; action += "an enum entry"; break;
                case 12: probe = probe.Far && random.Next(2) == 0 ? probe with { Far = false } : probe with { Far = true, FarMoved = !probe.FarMoved }; action += probe.Far ? "a file moved" : "a file deleted"; break;
                case 13: probe = probe with { Extra = !probe.Extra }; action += probe.Extra ? "a new file" : "a new file is gone"; break;
                case 14 when extra.Java is not null: probe = probe with { Java = probe.Java + 1 }; action += "a constant in Java"; break;
                default:
                    if (extra.Annotated is null)
                        goto case 8;
                    probe = probe with { Fields = probe.Fields % 4 + 1 };
                    action += "an annotated class";
                    break;
            }
            probes[place] = probe;
            Plant(place, probe, extra);
            yield return Compare(place, action);
        }
    }

    /// <summary>Строка в начале случайной функции.</summary>
    private string Body(string place, string file, string line)
    {
        var path = Path.Combine(At(place), file);
        var text = File.ReadAllText(path);
        var match = Function.Match(text);
        if (!match.Success)
            throw new Refusal($"{file}: нет функции с телом");
        File.WriteAllText(path, text.Insert(match.Index + match.Length, $"\n{match.Groups["space"].Value}    {line}"));
        return $"a body in {file}";
    }

    /// <summary>
    /// Ресурсы, привязка разметки и BuildConfig: из них плагин создаёт Java, которую компилируют рядом с Kotlin. Каждый шаг берёт состояние,
    /// оставленное другим worktree с другими ресурсами.
    /// </summary>
    private IEnumerable<Started> Android(string space)
    {
        const string Head = "xmlns:android=\"http://schemas.android.com/apk/res/android\"\n    android:layout_width=\"match_parent\"\n    android:layout_height=\"match_parent\"";
        var module = subject.Edit[..(subject.Edit.IndexOf("src/main/", StringComparison.Ordinal) + "src/main/".Length)];
        var (kotlin, resources) = (Path.GetDirectoryName(subject.Edit)!, module + "res");
        void Put(string place, string name, string? text)
        {
            var path = Path.Combine(At(place), name);
            if (text is null)
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
        }
        void Own(string place, bool view)
        {
            Put(place, $"{kotlin}/SfahView.kt", view ? "package sfah\n\nclass OwnView(context: android.content.Context, attributes: android.util.AttributeSet?) : android.view.View(context, attributes)\n" : null);
            Put(place, $"{resources}/layout/sfah_own.xml", $"<FrameLayout {Head}>\n    <sfah.OwnView android:id=\"@+id/sfah_own\" android:layout_width=\"match_parent\" android:layout_height=\"match_parent\" />\n</FrameLayout>\n");
        }
        void Layout(string place, bool there, bool used)
        {
            Put(place, $"{resources}/layout/sfah_page.xml", there ? $"<FrameLayout {Head}>\n    <TextView android:id=\"@+id/sfah_text\" android:layout_width=\"wrap_content\" android:layout_height=\"wrap_content\" />\n</FrameLayout>\n" : null);
            Put(place, $"{kotlin}/SfahPage.kt", used ? $"package sfah\n\nfun text(page: {space}.databinding.SfahPageBinding) = page.sfahText\n" : null);
        }
        void Text(string place, string? name) => Put(place, $"{resources}/values/sfah.xml", name is null ? null : $"<resources>\n    <string name=\"{name}\">sfah</string>\n</resources>\n");
        void Commit(string place) => Host.Run("git", ["-C", At(place), "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "--allow-empty", "-m", "sfah"]);
        foreach (var place in Places)
            Reset(place);

        // Первая сборка была с классом Java, которого в проекте нет. Нужно состояние без него.
        yield return Compare("feature", "the project as it is");
        Own("feature", view: true);
        yield return Compare("feature", "a layout with a view of the project");
        Pause();
        Renew("fix-2", "main");
        Own("fix-2", view: false);
        yield return Compare("fix-2", "new worktree, the same layout without the class of the view");
        Own("fix-2", view: true);
        yield return Compare("fix-2", "the class of the view is back");
        Pause();
        Renew("main", "main");
        Layout("main", there: true, used: true);
        yield return Compare("main", "new worktree, a new layout and its user");
        Pause();
        Renew("feature", "main");
        Layout("feature", there: false, used: false);
        Body("feature", subject.Edit, "println(1)");
        yield return Compare("feature", "new worktree, a generated class is gone");
        Layout("main", there: false, used: true);
        yield return Compare("main", "a generated class is gone, its user is left");
        Layout("main", there: false, used: false);
        yield return Compare("main", "its user is gone too");
        Pause();
        Renew("fix-2", "main");
        Text("fix-2", "sfah_one");
        Put("fix-2", $"{kotlin}/SfahText.kt", $"package sfah\n\nval text = {space}.R.string.sfah_one\n");
        yield return Compare("fix-2", "new worktree, a new string and its user");
        Pause();
        Renew("feature", "fix-2");
        Text("feature", "sfah_two");
        yield return Compare("feature", "new worktree, the string has another name, its user is left");
        Pause();
        Renew("main", "main");
        Commit("main");
        yield return Compare("main", "new worktree, another commit");
        Pause();
        Commit("main");
        Body("main", subject.Edit, "println(2)");
        yield return Compare("main", "another commit and a body");
        foreach (var place in Places)
            Reset(place);
    }

    /// <summary>
    /// Готовый список правок: у каждой одно место, и делает её новый worktree. Здесь собраны случаи, где инкрементальная сборка самого
    /// стока расходится с чистой: связи через плагин компилятора, аннотации, два файла с одним классом.
    /// </summary>
    public IEnumerable<Started> KotlinEdits(string list)
    {
        foreach (var place in Places)
            Reset(place);
        var first = Compare("feature", "first build");
        yield return first;
        if (first.Step.Exit != 0)
            throw new Refusal("пример не собирается");
        Settle(60);
        foreach (var edit in JsonNode.Parse(File.ReadAllText(Host.At(list)))!.AsArray().Select(e => e!.AsObject()))
        {
            var name = (string)edit["name"]!;
            if (Only is not null && Only != name)
                continue;
            Pause();
            Reset("fix-2");
            string Place(string key) => Path.Combine(At("fix-2"), (string)edit[key]!);
            if (edit.ContainsKey("create"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Place("create"))!);
                File.WriteAllText(Place("create"), (string)edit["text"]!);
            }
            else if (edit.ContainsKey("delete"))
                File.Delete(Place("delete"));
            else if (edit.ContainsKey("move"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Place("to"))!);
                File.Move(Place("move"), Place("to"));
            }
            else
                Replace("fix-2", (string)edit["file"]!, Regex.Escape((string)edit["from"]!), ((string)edit["to"]!).Replace("$", "$$", StringComparison.Ordinal));
            yield return Compare("fix-2", name);
        }
    }

    /// <summary>Постоянная часть: каждый шаг делает новый worktree рядом с собранным, и каждый ловит свою ошибку.</summary>
    public IEnumerable<Started> KotlinTraps()
    {
        const string Lib = "lib/src/main/kotlin/lib/", Models = "models/src/main/kotlin/models/", Graph = "graph/src/main/kotlin/graph/";
        string[] lib = [":lib:compileKotlin"], models = [":models:kspKotlin", ":models:compileKotlin"], graph = [":graph:kaptGenerateStubsKotlin", ":graph:compileKotlin"];
        foreach (var place in Places)
            Reset(place);
        var first = Compare("feature", "first build");
        yield return first;
        if (first.Step.Exit != 0)
            throw new Refusal("пример не собирается");
        Settle(60);
        Started New(string action, string[] based, params (string File, string Pattern, string Text)[] edits)
        {
            if (Only is not null && Only != action)
                return Skipped;
            Pause();
            Reset("fix-2");
            foreach (var (file, pattern, text) in edits)
                Replace("fix-2", file, pattern, text);
            return Compare("fix-2", "new worktree, " + action, based);
        }
        yield return New("a body", lib, (Lib + "Filler1.kt", "= 1", "= 100"));
        yield return New("a constant", [.. lib, ":lib:compileJava"], (Lib + "Numbers.kt", "LIMIT = 10", "LIMIT = 11"));
        yield return New("the body of an inline function", lib, (Lib + "Numbers.kt", @"value \+ value", "value + value + 1"));
        yield return New("a signature", lib, (Lib + "Numbers.kt", @"scale\(value: Int\)", "scale(value: Int, more: Int = 1)"));
        yield return New("an inferred type", lib, (Lib + "Numbers.kt", @"get\(\) = 4", "get() = 4L"));
        yield return New("a constant in Java", lib, ("lib/src/main/java/lib/Steps.java", "STEP = 5", "STEP = 6"));
        yield return New("a compiler option", [], ("lib/build.gradle.kts", @"\z", "\nkotlin {\n    compilerOptions.freeCompilerArgs.add(\"-Xno-param-assertions\")\n}\n"));
        yield return New("another version of a processor", [], ("models/build.gradle.kts", "moshi-kotlin-codegen:1.15.2", "moshi-kotlin-codegen:1.14.0"));
        yield return New("one more processor", [], ("models/build.gradle.kts", @"\n}\n*\z", "\n    ksp(\"dev.zacsweers.autoservice:auto-service-ksp:1.2.0\")\n}\n"));
        // KSP сам замечает другой путь процессоров: он хранит его в своей памяти и тогда начинает с нуля. Инкрементальный javac этого не делает,
        // поэтому состояние, сделанное без процессора, здесь дало бы класс без его службы.
        yield return New("a processor for Java", [], ("lib/build.gradle.kts", Regex.Escape("compileOnly(\"com.google.auto.service:auto-service-annotations:1.1.1\")"),
            "compileOnly(\"com.google.auto.service:auto-service-annotations:1.1.1\")\n    annotationProcessor(\"com.google.auto.service:auto-service:1.1.1\")"));
        yield return New("a class for KSP", models, (Models + "User.kt", "val age: Int", "val age: Int, val city: String? = null"));
        // Адаптер Order создан из Order.kt, а меняется предок: связь видна только в таблице обращений KSP.
        yield return New("the parent of a class for KSP", models, (Models + "Base.kt", "\n}", "\n    var more: String? = null\n}"));
        yield return New("a class for KSP loses its annotation", models, (Models + "Order.kt", @"@JsonClass\(generateAdapter = true\)", ""));
        yield return New("a class for kapt", graph, (Graph + "Fuel.kt", "Int = 7", "Int = 7\n    var grade: String = \"\""), (Graph + "Fuel.kt", "Long = 0", "Long = 0\n    var grade: String = \"\""));
        // Снятие @Mapper убирает созданный kapt файл Java: компилятор Kotlin тогда всё равно собирает модуль целиком, и Bases.Shape.LOST отказывается раскладывать состояние зря.
        yield return New("a class for kapt loses its annotation", [":graph:kaptGenerateStubsKotlin"], (Graph + "Spare.kt", @"@Mapper\n", ""));
        if (Only is null)
        {
            Pause();
            Reset("fix-2");
            File.Delete(Path.Combine(At("fix-2"), Lib + "Filler2.kt"));
            yield return Compare("fix-2", "new worktree, a file deleted", lib);
            Pause();
            Reset("fix-2");
            Directory.CreateDirectory(Path.Combine(At("fix-2"), Lib + "moved"));
            File.Move(Path.Combine(At("fix-2"), Lib + "Filler3.kt"), Path.Combine(At("fix-2"), Lib + "moved/Filler3.kt"));
            yield return Compare("fix-2", "new worktree, a file moved", lib);
            // Дальше тот же worktree: чужое состояние стало своим.
            Replace("fix-2", Lib + "Numbers.kt", "LIMIT = 10", "LIMIT = 12");
            yield return Compare("fix-2", "the next edit there");
            yield return New("a type error", [], (Lib + "Report.kt", @"= LIMIT", ": String = LIMIT"));
            Replace("fix-2", Lib + "Report.kt", ": String = LIMIT", "= LIMIT + 1");
            yield return Compare("fix-2", "the error is gone");
            // Много чужих файлов: состояние кладётся рядом с первым, и следующий worktree выбирает из двух.
            Pause();
            Reset("main");
            for (var i = 4; i <= 9; i++)
                Replace("main", $"{Lib}Filler{i}.kt", $"= {i}", $"= {i}00");
            File.WriteAllText(Path.Combine(At("main"), Lib + "Only.kt"), "package lib\n\nclass Only {\n    fun limit() = LIMIT\n}\n");
            yield return Compare("main", "new worktree, seven files", lib);
            yield return New("a body, two states to choose from", lib, (Lib + "Filler1.kt", "= 1", "= 101"));
            Pause();
            Renew("fix-2", "main");
            Replace("fix-2", Lib + "Numbers.kt", "LIMIT = 10", "LIMIT = 13");
            yield return Compare("fix-2", "new worktree with the files of main, a constant", lib);
        }
        yield return New("a folder shared with another task", [], ("gradle.properties", @"\z", "shared=1\n"), ("lib/src/main/java/lib/Steps.java", "STEP = 5", "STEP = 7"));
        // Состояние на полке испорчено: ответ обязан остаться верным.
        foreach (var data in Directory.EnumerateFiles(Path.Combine(Shelf!, "outputs"), "data", SearchOption.AllDirectories).Where(f => Regex.IsMatch(f, "/outputs/b[0-9a-f]/[0-9a-f]+-")))
        {
            var bytes = File.ReadAllBytes(data);
            for (var at = bytes.Length / 3; at < bytes.Length; at += 997)
                bytes[at] ^= 0xff;
            File.WriteAllBytes(data, bytes);
        }
        yield return New("the states are damaged", [], (Lib + "Filler1.kt", "= 1", "= 102"));
    }
}
