#!/usr/bin/env dotnet
// Проверяет правила классов на выдуманных сеансах: по одному на каждый случай из RULES.md и на найденные ошибки.
//
//   dotnet run --file agents/selftest.cs
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs
#:include lib/Classes.cs

const string build = "dotnet build App.csproj", test = "dotnet test App.csproj", noBuild = "dotnet test --no-build App.csproj";
return Provenance.Run(() =>
{
    Expect("правка, сборка, конец", Classes.Checking, [Edit("b"), Call(build, "b")]);
    Expect("правка, сборка, правка", Classes.Checking, [Edit("b"), Call(build, "b"), Edit("c")]);
    Expect("ошибка сборки, правка", Classes.Checking, [Edit("b"), Call(build, "b", "1"), Edit("c")]);
    Expect("сборка, тесты без сборки", Classes.Needed, [Edit("b"), Call(build, "b"), Call(noBuild, "b")]);
    Expect("тесты без сборки только после правки", Classes.Checking, [Edit("b"), Call(build, "b"), Edit("c"), Call(noBuild, "c")]);
    Expect("сборка, тесты со сборкой", Classes.Doubtful, [Edit("b"), Call(build, "b"), Call(test, "b")]);
    Expect("сборка до правок", Classes.Doubtful, [Call(build, "a"), Edit("b")]);
    Expect("та же сборка без правок", Classes.Repeated, [Edit("b"), Call(build, "b"), Call(build, "b")], 1);
    Expect("другая цель без правок", Classes.Checking, [Edit("b"), Call(build, "b"), Call("dotnet build Other.csproj", "b")], 1);
    Expect("запуск готовой программы", Classes.Needed, [Edit("b"), Call(build, "b"), Command("./bin/Debug/net10.0/App --help", "b")]);
    Expect("осмотр папки вывода", Classes.Doubtful, [Edit("b"), Call(build, "b"), Command("ls App/bin/Debug", "b")]);
    Expect("запуск внутри команды, которая потом правит", Classes.Needed, [Edit("b"), Call(build, "b"), Command("dotnet run --no-build & edit", "c", 5), Call("dotnet run --no-build --project App", "b", at: 1)]);
    Expect("тест сам собирает", Classes.Needed, [Edit("b"), Call(test, "b")]);
    Expect("оборвано", Classes.Doubtful, [Edit("b"), Call(build, "b", "", cut: "killed")]);
    Expect("двоичный журнал", Classes.Doubtful, [Edit("b"), Call(build + " -bl", "b")]);
    var wrong = Call(test, "b", "1");
    wrong["wall_s"] = "0.2";
    if (Classes.Of(Events([Edit("b"), wrong]), false).Count != 0)
        throw new Refusal("неверный параметр посчитан сборкой");
    if (Classes.Of(Events([Edit("b"), Call(noBuild, "b"), Call("dotnet restore", "b"), Call("dotnet --version", "b")]), false).Count != 0)
        throw new Refusal("не сборки посчитаны сборками");
    Console.WriteLine("правила классов: все случаи верны");
});

static void Expect(string name, string expected, Dictionary<string, string>[] rows, int index = 0)
{
    var found = Classes.Of(Events(rows), false)[index];
    if (found.Class != expected)
        throw new Refusal($"{name}: {found.Class} ({found.Why}), а нужно {expected}");
}

static Event[] Events(Dictionary<string, string>[] rows)
{
    // Сеанс начинается с чтения при исходном состоянии «a», шаг между действиями 10 секунд.
    rows = [Call("dotnet --list-sdks", "a"), .. rows];
    double at = 0;
    for (var i = 0; i < rows.Length; i++)
    {
        var step = rows[i]["at_s"] == "" ? 10 : double.Parse(rows[i]["at_s"]);
        var length = rows[i]["until_s"] == "" ? 5 : double.Parse(rows[i]["until_s"]);
        at += step;
        (rows[i]["n"], rows[i]["at_s"], rows[i]["until_s"]) = ($"{i + 1}", $"{at}", $"{at + length}");
    }
    return [.. rows.Select(r => new Event(r))];
}

static Dictionary<string, string> Row(string kind, string text)
{
    var row = "session n at_s until_s kind tool background text description folder code wall_s cpu_s peak_mb state state_after tree cut nested errors codes".Split(' ').ToDictionary(c => c, _ => "");
    (row["kind"], row["text"]) = (kind, text);
    return row;
}

static Dictionary<string, string> Edit(string after)
{
    var row = Row("edit", "App/A.cs");
    row["state_after"] = after;
    return row;
}

static Dictionary<string, string> Command(string text, string after, double length = 5)
{
    var row = Row("command", text);
    (row["state_after"], row["until_s"]) = (after, $"{length}");
    return row;
}

static Dictionary<string, string> Call(string text, string state, string code = "0", string cut = "", double at = 10)
{
    var row = Row("call", text);
    (row["tool"], row["state"], row["state_after"], row["code"], row["cut"], row["at_s"]) = (text.Split(' ')[0], state, state, code, cut, $"{at}");
    return row;
}
