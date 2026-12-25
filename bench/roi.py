#!/usr/bin/env python3
"""Обновляет таблицы в docs/ROI.md по bench/results. С --measure сначала мерит то, чего не хватает.

Таблицы стоят между строками <!-- table: имя --> и <!-- end of table -->, остальной текст написан руками.
Сток берётся только с той машины, где мерилась эта версия sfah. Измеренное второй раз не запускается,
поэтому прерванный замер продолжается той же командой.
"""

import argparse
import re
import subprocess
import sys
from pathlib import Path
from statistics import median

sys.dont_write_bytecode = True  # Иначе рядом с результатами появится __pycache__.
import bench  # noqa: E402
import report  # noqa: E402

HERE = Path(__file__).resolve().parent
RESULTS = HERE / "results"
ROI = HERE.parent / "docs/ROI.md"
NAMES = {"eshop": "eShop", "quartz": "Quartz.NET", "orchard": "OrchardCore"}
EDITS = [step for step in report.STEPS if not step.startswith("first")]
# Что мерить: компилятор, вариант, N. Сток с большим N сам остановится у предела времени или памяти.
SERIES = [
    ("sfah", "check", [1, 2, 4, 8, 16, 30]), ("sfah", "build", [1, 2, 4, 8]), ("sfah", "project", [1, 2, 4, 8]),
    ("stock", "shared", [1, 2, 4, 8, 16]), ("stock", "no-analyzers", [1, 4]), ("stock", "project", [1, 2, 4, 8]),
]


class Data:
    """Строки одной машины: сток и одна версия sfah."""

    def __init__(self, rows, machine, version):
        self.machine, self.version = machine, version
        self.rows = [row for row in rows if row["machine"] == machine and row["version"] in ("", version)]

    def find(self, repo, compiler, variant, n, step=None):
        key = (repo, compiler, variant, str(n))
        return [row for row in self.rows if (row["repo"], row["compiler"], row["variant"], row["n"]) == key and step in (None, row["step"])]

    def counts(self, repo, *variants):
        return sorted({int(row["n"]) for row in self.rows if row["repo"] == repo and (row["compiler"], row["variant"]) in variants})

    def repos(self, compiler, variant):
        found = {row["repo"] for row in self.rows if (row["compiler"], row["variant"]) == (compiler, variant)}
        return [repo for repo in NAMES if repo in found]

    def walls(self, *key):
        return [float(wall) for row in self.find(*key) if row["status"] == "ok" for wall in row["walls_s"].split(";")]

    def bad(self, *key):
        return {"oom": "out of memory", "timeout": "over 900 s", "disk": "out of disk"}.get(
            next((row["status"] for row in self.find(*key) if row["status"] != "ok"), None))

    def cell(self, *key):
        walls = self.walls(*key)
        return report.spread(walls) if walls else self.bad(*key) or "—"

    def peak(self, *key):
        peaks = [float(row["mem_peak_mb"]) for row in self.find(*key) if row["status"] == "ok"]
        text = f"{max(peaks) / 1024:.1f}" if peaks else "—"
        bad = self.bad(*key)
        return f"{text}, then {bad}" if peaks and bad else bad or text


def table(head, rows):
    return "\n".join(["| " + " | ".join(head) + " |", "|---|" + "--:|" * (len(head) - 1), *("| " + " | ".join(row) + " |" for row in rows)])


def difference(data, slow, fast):
    """Разность медиан, минус значит, что второй медленнее. Если повторы одного и другого перекрываются, разницы не видно."""
    slow, fast = ([median(map(float, row["walls_s"].split(";"))) for row in data.find(*key) if row["status"] == "ok"] for key in (slow, fast))
    if not slow or not fast:
        return "—"
    if min(slow) <= max(fast) and min(fast) <= max(slow):
        return "within spread"
    value = median(slow) - median(fast)
    return ("−" if value < 0 else "") + report.seconds(abs(value))


def conditions(data):
    head = next(path for path in RESULTS.glob("*.tsv") if path.read_text().startswith(f"# {data.machine},") and f"версия sfah {data.version}\n" in path.read_text())
    lines = head.read_text().splitlines()
    budget = sorted({line[len("# демон: "):] for line in lines if line.startswith("# демон: ")})
    text = f"sfah version: {data.version}. Machine: {report.english(lines[0][2:])}. Daemon with default settings: {report.english('; '.join(budget))}."
    written = re.search(r"<!-- conclusions for version (\S+) -->", ROI.read_text())
    if written and written[1] != data.version:
        text += f"\n\n**The text around the tables was written for version {written[1]} and has not been checked against these numbers.**"
    return text


def edits(data):
    parts = []
    for repo in data.repos("sfah", "check"):
        for n in (1, 4):
            rows = []
            for step in ["first", "first-warm", *EDITS]:
                stock, check = (repo, "stock", "shared", n, step), (repo, "sfah", "check", n, step)
                if data.walls(*stock) and data.walls(*check):
                    rows.append([report.STEPS[step], data.cell(*stock), data.cell(*check), difference(data, stock, check), data.cell(repo, "sfah", "build", n, step)])
            if rows:
                parts.append(f"{NAMES[repo]}, N = {n}, seconds:\n\n" + table(["step", "`dotnet build`", "`sfah check`", "saved", "`dotnet build` through sfah"], rows))
    return "\n\n".join(parts)


def scale(data):
    parts, chosen = [], ["leaf-body", "root-api", "leaf-file"]
    for repo in data.repos("sfah", "check"):
        head = ["N"] + [f"{report.STEPS[step]}: {name}" for step in chosen for name in ("stock", "check")]
        rows = [[str(n)] + [data.cell(repo, *variant, n, step) for step in chosen for variant in (("stock", "shared"), ("sfah", "check"))]
                for n in data.counts(repo, ("stock", "shared"), ("sfah", "check"))]
        parts.append(f"{NAMES[repo]}, seconds:\n\n" + table(head, rows))
    return "\n\n".join(parts)


def memory(data):
    parts, variants = [], [("stock", "shared"), ("sfah", "check"), ("sfah", "build")]
    for repo in data.repos("sfah", "check"):
        rows = [[str(n)] + [data.peak(repo, *variant, n) for variant in variants] for n in data.counts(repo, *variants)]
        parts.append(f"{NAMES[repo]}, peak over all steps, GB:\n\n" + table(["N", "`dotnet build`", "`sfah check`", "`dotnet build` through sfah"], rows))
    return "\n\n".join(parts)


def analyzers(data):
    parts = []
    for repo in data.repos("stock", "no-analyzers"):
        with_check = repo in data.repos("sfah", "check")
        for n in data.counts(repo, ("stock", "no-analyzers")):
            rows = []
            for step in ["first", "first-warm", *EDITS]:
                full, bare, check = ((repo, *variant, n, step) for variant in (("stock", "shared"), ("stock", "no-analyzers"), ("sfah", "check")))
                if data.walls(*full) and data.walls(*bare):
                    row = [report.STEPS[step], data.cell(*full), data.cell(*bare), difference(data, full, bare)]
                    rows.append(row + [data.cell(*check), difference(data, bare, check)] if with_check else row)
            head = ["step", "stock", "stock without analyzers", "due to analyzers"] + (["`sfah check`", "due to sfah"] if with_check else [])
            if rows:
                parts.append(f"{NAMES[repo]}, N = {n}, seconds:\n\n" + table(head, rows))
    return "\n\n".join(parts)


def project(data):
    parts = []
    for repo in data.repos("sfah", "project"):
        for n in (1, 4):
            rows = [[report.STEPS[step], data.cell(repo, "stock", "project", n, step), data.cell(repo, "sfah", "project", n, step)]
                    for step in EDITS if data.walls(repo, "stock", "project", n, step)]
            if rows:
                parts.append(f"{NAMES[repo]}, N = {n}, seconds:\n\n" + table(["step", "`dotnet build <project>`", "`sfah check <project>`"], rows))
    return "\n\n".join(parts)


TABLES = {"conditions": conditions, "edits": edits, "growth with N": scale, "memory": memory, "analyzers": analyzers, "project": project}


def results_file(compiler, version, machine):
    """Файл этой машины. Чужие результаты не дополняются: номер в имени отличает машины."""
    prefix = f"sfah-{version}" if compiler == "sfah" else "stock-control"
    for number in range(1, 100):
        path = RESULTS / (f"{prefix}.tsv" if number == 1 else f"{prefix}-{number}.tsv")
        if not path.exists() or path.read_text().startswith(f"# {machine},"):
            return path
    sys.exit(f"слишком много файлов {prefix}")


def measure(repos, limit_n):
    version, machine = bench.sfah_version(), bench.machine()
    if version.endswith("-dirty"):
        sys.exit("в src, worker или roslyn есть незакоммиченные правки: числа не к чему привязать")
    for repo in repos:
        for compiler, variant, counts in SERIES:
            data = Data(report.load(RESULTS), machine, version)
            left = []
            for n in counts:
                found = data.find(repo, compiler, variant, n)
                if any(row["status"] in ("oom", "timeout", "disk") for row in found):
                    break
                if n <= limit_n and not any(row["step"] == bench.LATE_STEPS[-1] and row["status"] == "ok" for row in found):
                    left.append(str(n))
            if left:
                subprocess.run([sys.executable, str(HERE / "bench.py"), "--repos", repo, "--compiler", compiler, "--variants", variant,
                                "--n", ",".join(left), "--out", str(results_file(compiler, version, machine))], check=True)
    return version


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--measure", action="store_true", help="домерить недостающее для собранного sfah (Linux, root, несколько часов)")
    parser.add_argument("--repos", default="eshop,quartz", help="проекты для --measure")
    parser.add_argument("--max-n", type=int, default=30, help="наибольшее N для --measure")
    parser.add_argument("--version", help="версия sfah для таблиц, по умолчанию последняя измеренная")
    options = parser.parse_args()
    version = measure(options.repos.split(","), options.max_n) if options.measure else options.version

    rows = report.load(RESULTS)
    ours = [row for row in rows if row["version"] and version in (None, row["version"])]
    if not ours:
        sys.exit(f"нет замеров sfah {version or ''}".strip())
    last = max(ours, key=lambda row: row["time"])
    data = Data(rows, last["machine"], last["version"])
    text = ROI.read_text()
    for name, build in TABLES.items():
        block = re.compile(rf"(<!-- table: {name} -->\n).*?(<!-- end of table -->)", re.S)
        if not block.search(text):
            sys.exit(f"в {ROI} нет места для таблицы «{name}»")
        content = build(data) or "Not measured."
        text = block.sub(lambda match: f"{match[1]}\n{content}\n\n{match[2]}", text, count=1)
    ROI.write_text(text)
    print(f"{ROI.relative_to(HERE.parent)}: sfah {data.version}, {data.machine}")


if __name__ == "__main__":
    main()
