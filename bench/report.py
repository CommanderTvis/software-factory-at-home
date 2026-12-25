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
    "first": "first build, cold servers", "first-warm": "first build, warm servers", "noop": "no edits", "leaf-body": "method body, leaf", "root-body": "method body, root",
    "root-api": "API, root", "undo": "API edit undone", "leaf-file": "new file, leaf", "root-file": "new file, root", "leaf-red": "type error, leaf",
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


def english(text):
    """Заголовки файлов результатов русские, а отчёты английские."""
    for old, new in {
        "ядер ": "cores: ", "ОЗУ ": "RAM ", "предел cgroup ": "cgroup limit ", "бюджет ": "budget ", "мест ": "slots: ", " МБ": " MB",
    }.items():
        text = text.replace(old, new)
    return text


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
        print(f"## {repo}, {english(machine)}\n")
        print("How long one agent waits, in seconds: median and range. Memory and CPU: median per step, all worktrees together.\n")
        print("| N | step | variant | time, s | CPU, s | peak memory, MB | after the step, MB | runs |")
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
                print(f"Disk per worktree, {compiler}: {min(disk):.0f} to {max(disk):.0f} MB.", end=" ")
        steal = [float(r["steal_pct"]) for r in own]
        print(f"CPU time stolen from the VM: median {median(steal):.1f}%, maximum {max(steal):.1f}%.\n")


if __name__ == "__main__":
    main()
