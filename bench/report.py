#!/usr/bin/env python3
"""Сводит bench/results/*.tsv в таблицы Markdown: медиана и размах, стоковый компилятор рядом с sfah."""

import argparse
import csv
from collections import defaultdict
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent
STEPS = {
    "first": "первая, серверы холодные", "first-warm": "первая, серверы прогреты", "noop": "без правок", "leaf-body": "тело, лист", "root-body": "тело, корень",
    "root-api": "API, корень", "undo": "откат API",
}
MISSING = "не измерено"


def load(directory):
    rows = []
    for path in sorted(directory.glob("*.tsv")):
        lines = (line for line in path.read_text().splitlines() if not line.startswith("#"))
        rows += csv.DictReader(lines, delimiter="\t")
    return rows


def seconds(value):
    return f"{value:.0f}" if value >= 10 else f"{value:.1f}"


def spread(values):
    middle = seconds(median(values))
    return middle if len(values) == 1 else f"{middle} ({seconds(min(values))}–{seconds(max(values))})"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results", type=Path, default=HERE / "results")
    rows = load(parser.parse_args().results)
    groups, order = defaultdict(list), {}
    for row in rows:
        groups[row["repo"], row["compiler"], row["variant"], int(row["n"]), row["step"]].append(row)
        order.setdefault((row["repo"], int(row["n"])), None)

    def sfah_wall(repo, variant, n, step):
        # project сравнивается с check: обе отвечают на вопрос «компилируется ли», остальное с полной сборкой.
        found = groups.get((repo, "sfah", variant, n, step), [])
        walls = [float(w) for row in found if row["status"] == "ok" for w in row["walls_s"].split(";")]
        return spread(walls) if walls else MISSING

    for repo in dict.fromkeys(repo for repo, _ in order):
        print(f"## {repo}\n")
        print("Время ожидания одного агента в секундах: медиана и размах. Память и CPU: медиана на шаг, все worktree вместе.\n")
        print("| N | шаг | вариант | время, с | CPU, с | пик памяти, МБ | после шага, МБ | замеров | sfah check, с | sfah build, с |")
        print("|--:|---|---|--:|--:|--:|--:|--:|--:|--:|")
        for n in sorted(n for name, n in order if name == repo):
            for step, title in STEPS.items():
                for key, found in groups.items():
                    if key[0] != repo or key[1] != "stock" or key[3:] != (n, step):
                        continue
                    good = [row for row in found if row["status"] == "ok"]
                    bad = sorted({row["status"] for row in found if row["status"] != "ok"})
                    if good:
                        walls = [float(w) for row in good for w in row["walls_s"].split(";")]
                        middle = [f"{median(float(row[c]) for row in good):.0f}" for c in ("cpu_s", "mem_peak_mb", "mem_after_mb")]
                        cells = [spread(walls), *middle, str(len(good))]
                    else:
                        cells = ["—"] * 4 + ["0"]
                    if bad:
                        cells[0] += f" [{', '.join(bad)}]"
                    print(f"| {n} | {title} | {key[2]} | " + " | ".join(cells)
                          + f" | {sfah_wall(repo, 'check', n, step)} | {sfah_wall(repo, 'build', n, step)} |")
        disk = [float(r["disk_mb"]) for r in rows if r["repo"] == repo and r["disk_mb"] != "-" and r["variant"] != "project"]
        steal = [float(r["steal_pct"]) for r in rows if r["repo"] == repo]
        if disk:
            print(f"\nДиск на worktree (bin и obj всего решения): {median(disk):.0f} МБ.", end="")
        print(f" Время, отнятое у VM: медиана {median(steal):.1f}%, максимум {max(steal):.1f}%.\n")


if __name__ == "__main__":
    main()
