using System.Text;
using System.Text.Json;

namespace Sfah.Fuzz;

/// <summary>
/// Самостоятельный случай: папка, которой для повтора хватает sfah, git и bash. Правки лежат обычными файлами.
/// </summary>
internal static class Case
{
    private const string Deleted = "deleted.txt";

    private sealed record StepInfo(int Round, int Tree, string Kind, string Note, bool Commit, int RaceMs, bool Build, string Folder);

    private sealed record Info(string? Sdk, string Target, int Seed, Difference Difference, StepInfo[] Steps);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Write(string directory, Finding finding, Scenario scenario, Difference difference, string remark)
    {
        Tool.Delete(directory);
        State.Write(Path.Combine(directory, "start"), scenario.Start, finding.Binary);
        var steps = new List<StepInfo>();
        foreach (var (round, index) in scenario.Rounds.Select((r, i) => (r, i)))
        {
            foreach (var step in round)
            {
                var folder = $"steps/{steps.Count + 1:00}-tree{step.Tree}";
                steps.Add(new StepInfo(index, step.Tree, step.Kind, step.Note, step.Commit, step.RaceMs, step.Build, folder));
                var target = Path.Combine(directory, folder);
                Directory.CreateDirectory(target);
                State.Write(target, step.Writes.Where(w => w.Value is not null));
                var deleted = step.Writes.Where(w => w.Value is null).Select(w => w.Key + "\n").ToArray();
                if (deleted.Length > 0)
                    File.WriteAllText(Path.Combine(target, Deleted), string.Concat(deleted));
            }
        }
        File.WriteAllText(Path.Combine(directory, "case.json"), JsonSerializer.Serialize(new Info(finding.Settings.Sdk, finding.Settings.Target, finding.Seed, difference, [.. steps]), Json) + "\n");
        File.WriteAllText(Path.Combine(directory, "README.md"), Describe(finding, difference, steps, remark));
        var script = Path.Combine(directory, "repro.sh");
        File.WriteAllText(script, Script(finding.Settings.Target, difference, steps));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, (UnixFileMode)Convert.ToInt32("755", 8));
    }

    /// <summary>Читает случай обратно, чтобы повторить его теми же средствами, которыми он найден.</summary>
    public static (Scenario Scenario, IReadOnlyDictionary<string, byte[]> Binary, string? Sdk, string Target, Difference Difference) Read(string directory)
    {
        var info = JsonSerializer.Deserialize<Info>(File.ReadAllText(Path.Combine(directory, "case.json")), Json)!;
        var (start, binary) = State.Read(Path.Combine(directory, "start"));
        var rounds = info.Steps.GroupBy(s => s.Round).OrderBy(g => g.Key).Select(group => group.Select(step =>
        {
            var folder = Path.Combine(directory, step.Folder);
            var (written, _) = Directory.Exists(folder) ? State.Read(folder) : (new State(System.Collections.Immutable.ImmutableSortedDictionary<string, string>.Empty), []);
            var writes = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (path, text) in written.Files.Where(f => f.Key != Deleted))
                writes[path] = text;
            foreach (var path in written.Files.TryGetValue(Deleted, out var list) ? list.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
                writes[path] = null;
            return new Step(step.Tree, step.Kind, step.Note, writes, step.Commit, step.RaceMs, step.Build);
        }).ToArray());
        return (new Scenario(start, [.. rounds]), binary, info.Sdk, info.Target, info.Difference);
    }

    private static string Describe(Finding finding, Difference difference, List<StepInfo> steps, string remark)
    {
        var text = new StringBuilder();
        text.Append($"# {char.ToUpperInvariant(difference.Kind[0])}{difference.Kind[1..]}\n\n");
        text.Append($"Ответ `sfah check` сравнивается с «{difference.Against}». SDK {finding.Settings.Sdk ?? "по умолчанию"}, seed {finding.Seed}. {remark}\n\n");
        text.Append("Повторить без фаззера: `SFAH=путь/к/sfah ./repro.sh`. Код 1 означает, что расхождение есть.\n\n");
        text.Append("## Шаги\n\nНачальное состояние лежит в `start`, файлы каждого шага — в `steps`. После каждого шага идёт `sfah check`.\n\n");
        foreach (var (step, index) in steps.Select((s, i) => (s, i)))
            text.Append($"{index + 1}. worktree {step.Tree}, {step.Kind}: {step.Note.ReplaceLineEndings(" ")}{(step.Commit ? ", затем коммит" : "")}{(step.Build && step.Note != "dotnet build" ? ", затем dotnet build" : "")}{(step.RaceMs > 0 ? $", запись через {step.RaceMs} мс после начала другой проверки" : "")}\n");
        text.Append("\nОписание шага сделано при поиске. После сжатия в файлах шага могла остаться только часть этой правки.\n\n## Расхождение\n\n```\n");
        foreach (var line in difference.Missing)
            text.Append($"нет:     {line}\n");
        foreach (var line in difference.Extra)
            text.Append($"лишнее:  {line}\n");
        return text.Append("```\n").ToString();
    }

    private static string Script(string target, Difference difference, List<StepInfo> steps)
    {
        var text = new StringBuilder($$"""
            #!/usr/bin/env bash
            # Повторяет случай на пустом кэше. Код 1 — расхождение есть, 0 — его нет.
            set -euo pipefail
            here=$(cd "$(dirname "$0")" && pwd)
            sfah=${SFAH:-sfah}
            [[ "$sfah" != */* ]] || sfah=$(cd "$(dirname "$sfah")" && pwd)/$(basename "$sfah")
            work=$(cd "$(mktemp -d)" && pwd -P)
            export SFAH_HOME="$work/home" SFAH_MEMORY_MB=${SFAH_MEMORY_MB:-1024}
            finish() {
              for home in "$work/home" "$work/full-home"; do
                [[ ! -d "$home" ]] || SFAH_HOME="$home" "$sfah" stop > /dev/null 2>&1 || true
              done
              rm -rf "$work"
            }
            trap finish EXIT

            tree() { [[ -d "$work/tree$1" ]] || { cp -R "$here/start" "$work/tree$1"; echo "gitdir: elsewhere" > "$work/tree$1/.git"; }; }
            put() {
              local from="$here/$2" to="$work/tree$1" path
              [[ -d "$from" ]] || return 0
              (cd "$from" && find . -type f ! -name {{Deleted}} -print0) | while IFS= read -r -d '' path; do
                mkdir -p "$(dirname "$to/$path")"
                cat "$from/$path" > "$to/$path"
              done
              if [[ -f "$from/{{Deleted}}" ]]; then
                while IFS= read -r path; do rm -f "$to/$path"; done < "$from/{{Deleted}}"
              fi
            }
            check() { (cd "$work/tree$1" && "$sfah" check "{{target}}" --limit 0 "${@:2}" 2> "$work/errors$1") > "$work/answer$1" && echo 0 > "$work/code$1" || echo $? > "$work/code$1"; }
            build() { (cd "$work/tree$1" && dotnet {{string.Join(' ', StockBuild.Arguments(target).Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}} > /dev/null) || true; }
            answer() { sed "s|$work/tree$1|{root}|g" "$work/answer$1" | grep -v "; проверено " | sed -E "s#^([^/{:][^:]*\\([0-9]+,[0-9]+\\): )#{root}/\\1#" | LC_ALL=C sort; echo "код $(cat "$work/code$1")"; }


            """);
        foreach (var round in steps.GroupBy(s => s.Round))
        {
            var together = round.Count() > 1;
            foreach (var step in round)
            {
                var put = $"put {step.Tree} {step.Folder}";
                var check = $"{(step.Build ? $"build {step.Tree}; " : "")}check {step.Tree}";
                var body = step.RaceMs > 0 ? $"check {step.Tree} & sleep {step.RaceMs / 1000.0:0.000}; {put}; wait $!; {check}" : $"{put}; {check}";
                text.Append($"tree {step.Tree}\n").Append(together ? $"({body}) &\n" : body + "\n");
            }
            if (together)
                text.Append("wait\n");
        }
        var last = steps[^1].Tree;
        text.Append($"\nanswer {last} > \"$work/ours\"\n");
        text.Append(difference.Against == Difference.Stock
            ? $$"""
              cs='(error|warning) CS[0-9]+:'
              grep -E "$cs" "$work/ours" | LC_ALL=C sort -u > "$work/ours-cs" || true
              cp -R "$work/tree{{last}}" "$work/stock"
              find "$work/stock" -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
              (cd "$work/stock" && dotnet {{string.Join(' ', StockBuild.Arguments(target).Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}} || true) |
                sed -E "s|$work/stock|{root}|g; s|^CSC : ||; s| \[[^]]*\]\$||" | grep -E "$cs" | LC_ALL=C sort -u > "$work/stock-cs" || true
              if diff "$work/stock-cs" "$work/ours-cs"; then echo "расхождения нет"; else echo "расхождение: < стоковый csc, > sfah check. Проекты, зависящие от сломанных, csc не компилирует"; exit 1; fi

              """
            : $$"""
              grep "не подтвердился" "$work/errors{{last}}" && exit 1
              # Полная проверка идёт в чистой копии: чужие obj и bin ей тоже мешали бы.
              cp -R "$work/tree{{last}}" "$work/treefull"
              find "$work/treefull" -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
              export SFAH_HOME="$work/full-home"
              check full --no-cache
              answer full > "$work/full"
              if diff "$work/full" "$work/ours"; then echo "расхождения нет"; else echo "расхождение: < полная проверка, > sfah check"; exit 1; fi

              """);
        return text.ToString();
    }
}
