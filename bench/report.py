#!/usr/bin/env python3
"""Сводит bench/results/*.tsv в таблицы Markdown: медиана и размах, стоковый компилятор рядом с sfah.

Числа с разных машин в одну таблицу не попадают: машину называет первая строка файла, версию sfah вторая.
"""

import argparse
import csv
import re
from collections import defaultdict
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent
STEPS = {
    "first": "первая, серверы холодные", "first-warm": "первая, серверы прогреты", "noop": "без правок", "leaf-body": "тело, лист", "root-body": "тело, корень",
    "root-api": "API, корень", "undo": "откат API", "leaf-file": "новый файл, лист", "root-file": "новый файл, корень", "leaf-red": "ошибка типов, лист",
}


def load(directory):
    rows = []
    for path in sorted(directory.glob("*.tsv")):
        lines = path.read_text().splitlines()
        machine = re.match(r"# (.*?), ядер (\d+)", lines[0])
        version = re.search(r"версия sfah (\S+)", lines[1])
        for row in csv.DictReader((line for line in lines if not line.startswith("#")), delimiter="\t"):
            rows.append(row | {
                "machine": f"{machine[1]}, ядер {machine[2]}" if machine else path.name,
                "version": version[1] if version and row["compiler"] == "sfah" else "",
                "file": path.name,
            })
    return rows


def seconds(value):
    return f"{value:.0f}" if value >= 10 else f"{value:.1f}" if value >= 1 else f"{value:.2f}"


def spread(values):
    middle = seconds(median(values))
    return middle if len(values) == 1 else f"{middle} ({seconds(min(values))}–{seconds(max(values))})"


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--results", type=Path, default=HERE / "results")
    rows = load(parser.parse_args().results)
    places = dict.fromkeys((row["repo"], row["machine"]) for row in rows)
    for repo, machine in places:
        own = [row for row in rows if (row["repo"], row["machine"]) == (repo, machine)]
        groups = defaultdict(list)
        for row in own:
            groups[int(row["n"]), row["step"], row["compiler"] != "stock", f"{row['compiler']} {row['version']}".strip(), row["variant"]].append(row)
        print(f"## {repo}, {machine}\n")
        print("Время ожидания одного агента в секундах: медиана и размах. Память и CPU: медиана на шаг, все worktree вместе.\n")
        print("| N | шаг | вариант | время, с | CPU, с | пик памяти, МБ | после шага, МБ | замеров |")
        print("|--:|---|---|--:|--:|--:|--:|--:|")
        order = {step: number for number, step in enumerate(STEPS)}
        for n, step, late, compiler, variant in sorted(groups, key=lambda key: (key[0], order[key[1]], key[2])):
            found = groups[n, step, late, compiler, variant]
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
            print(f"| {n} | {STEPS[step]} | {compiler} {variant} | " + " | ".join(cells) + " |")
        print()
        for compiler in dict.fromkeys(row["compiler"] for row in own):
            disk = [float(r["disk_mb"]) for r in own if r["compiler"] == compiler and r["disk_mb"] != "-" and r["variant"] != "project"]
            if disk:
                print(f"Диск на worktree у {compiler}: от {min(disk):.0f} до {max(disk):.0f} МБ.", end=" ")
        steal = [float(r["steal_pct"]) for r in own]
        print(f"Время, отнятое у VM: медиана {median(steal):.1f}%, максимум {max(steal):.1f}%.\n")


if __name__ == "__main__":
    main()
