"""Расписание проверки решения: сколько в ней работы, каков критический путь и сколько она заняла бы на другой машине.

Вход — запись воркера с SFAH_TRACE, снятая с SFAH_PARALLEL=1: только тогда процессорное время стадии принадлежит ей одной.

    uv run --no-project profiling/schedule.py запись.tsv [--cores 4] [--slow 0.4]

Стадия описана двумя числами: работа и та её часть, которая идёт на одном потоке. Вторая выводится из времени стадии
на машине, где снята запись (--cores). Расчёт не знает про мусорщик, кэши процессора, частоту и диск, поэтому сначала
его сверяют с настоящими прогонами.
"""

import argparse
import sys
from collections import defaultdict
from pathlib import Path

HELD = ["read", "generate", "declare", "bodies", "rest", "reference"]
EARLY = ["read", "generate", "declare", "reference"]


class Project:
    def __init__(self):
        self.dependencies = []
        self.analyzer = False
        self.stages = defaultdict(lambda: [0.0, 0.0])
        self.cached = True


def load(path):
    """Запросы записи: каждый — словарь проектов."""
    requests, projects = [], None
    for line in Path(path).read_text().splitlines():
        kind, *values = line.split("\t")
        if kind == "begin":
            projects = defaultdict(Project)
        elif kind == "node":
            node = projects[values[0]]
            node.analyzer = values[1] == "analyzer"
            node.dependencies = [d for d in values[2].split("|") if d]
        elif kind == "stage":
            node = projects[values[0]]
            if values[1] == "wait":
                continue
            node.cached &= values[1] in ("key", "cached", "early")
            stage = node.stages[values[1]]
            stage[0] += float(values[4]) / 1000
            stage[1] += (float(values[3]) - float(values[2])) / 1000
        elif kind == "end":
            requests.append(dict(projects))
    return requests


def split(cpu, wall, cores):
    """Работа стадии на одном потоке и на всех: wall = serial + parallel / cores."""
    if cores == 1:
        return cpu, 0.0
    serial = max(0.0, min((wall - cpu / cores) / (1 - 1 / cores), max(cpu, 0.0)))
    return serial, max(cpu - serial, 0.0)


def phases(project, cores, pipeline):
    """Что проект делает до места в очереди, до публикации ссылочной сборки и после неё."""
    def take(names):
        return [part for name in names if name in project.stages for part in [split(*project.stages[name], cores)]]
    before = take(["key", "cached"])
    if project.cached:
        return before, [], []
    if pipeline and not project.analyzer:
        return before, take(EARLY), take(["bodies", "rest"])
    return before, take(HELD), []


def ranks(projects, plan):
    """Самый длинный путь от начала проекта до конца проверки, если ядер хватает всем."""
    dependents = defaultdict(list)
    for name, project in projects.items():
        for dependency in project.dependencies:
            dependents[dependency].append(name)
    known = {}

    def visit(name, wide=64):
        if name not in known:
            before, early, late = (sum(s + p / wide for s, p in part) for part in plan[name])
            known[name] = before + early + max([late] + [visit(d) for d in dependents[name]])
        return known[name]

    sys.setrecursionlimit(10000)
    for name in projects:
        visit(name)
    return known, dependents


def simulate(projects, traced, speeds, pipeline, slots=None, limit=None, by_rank=True, bodies_later=False):
    """
    slots — постоянное число мест. Без него проект начинается, когда есть свободное ядро, но живых не больше limit.
    bodies_later — тела ждут, пока есть проекты, которые можно начать.
    """
    plan = {name: phases(project, traced, pipeline) for name, project in projects.items()}
    rank, dependents = ranks(projects, plan)
    cores = len(speeds)
    waits = {name: len(project.dependencies) for name, project in projects.items()}
    queue, bodies, running = [], [], {}
    clock, used = 0.0, 0.0

    def start(name, stage):
        # Очередь работ проекта: (последовательная, параллельная) часть каждой фазы.
        work = [part for part in plan[name][stage] if part[0] + part[1] > 1e-9]
        running[name] = [stage, [list(part) for part in work]]

    def release(name):
        for dependent in dependents[name]:
            waits[dependent] -= 1
            if waits[dependent] == 0:
                start(dependent, 0)

    for name, count in waits.items():
        if count == 0:
            start(name, 0)
    while running or queue or bodies:
        moved = True
        while moved:
            moved = False
            for name, (stage, work) in list(running.items()):
                if work:
                    continue
                del running[name]
                moved = True
                if stage == 0 and plan[name][1]:
                    queue.append(name)
                elif stage == 1:
                    release(name)
                    if plan[name][2] and bodies_later:
                        bodies.append(name)
                    elif plan[name][2]:
                        start(name, 2)
                elif stage == 0:
                    release(name)
            alive = sum(stage > 0 for stage, _ in running.values()) + len(bodies)
            demand = sum(1 if work and work[0][0] > 1e-9 else cores for _, work in running.values() if work)
            while queue and (alive < slots if slots else alive == 0 or demand < cores and (not limit or alive < limit)):
                name = max(queue, key=rank.get) if by_rank else queue[0]
                queue.remove(name)
                start(name, 1)
                alive += 1
                demand += 1
                moved = True
            while bodies and demand < cores:
                start(bodies.pop(0), 2)
                demand += cores
                moved = True
        if not running:
            break
        serial = [w for _, w in running.values() if w[0][0] > 1e-9]
        parallel = [w for _, w in running.values() if w[0][0] <= 1e-9]
        threads = len(serial) + (cores if parallel else 0)
        busy = min(threads, cores)
        rate = sum(speeds[:busy]) / threads
        pool = rate * cores / len(parallel) if parallel else 0.0
        step = min([w[0][0] / rate for w in serial] + [w[0][1] / pool for w in parallel])
        clock += step
        used += step * busy
        for w in serial:
            w[0][0] -= step * rate
        for w in parallel:
            w[0][1] -= step * pool
        for w in serial + parallel:
            if w[0][0] <= 1e-9 and w[0][1] <= 1e-9:
                w.pop(0)
    return clock, used / clock if clock else 0.0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("trace")
    parser.add_argument("--cores", type=int, default=4, help="ядер у машины, где снята запись")
    parser.add_argument("--slow", type=float, default=0.4, help="скорость медленного ядра относительно быстрого")
    parser.add_argument("--limit", type=int, help="сколько проектов позволяет держать память")
    parser.add_argument("--stages", action="store_true", help="работа по стадиям и самые тяжёлые проекты")
    options = parser.parse_args()
    machines = [("1", [1.0]), ("2", [1.0] * 2), ("4", [1.0] * 4), ("8", [1.0] * 8), ("12", [1.0] * 12), ("8+4", [1.0] * 8 + [options.slow] * 4)]
    for number, projects in enumerate(load(options.trace), 1):
        live = {name: p for name, p in projects.items() if not p.cached}
        work = sum(cpu for p in projects.values() for cpu, _ in p.stages.values())
        print(f"\nзапрос {number}: проектов {len(projects)}, проверено {len(live)}, работа {work:.1f} с")
        if options.stages:
            total = defaultdict(float)
            for project in projects.values():
                for name, (cpu, _) in project.stages.items():
                    total[name] += cpu
            print("  по стадиям: " + ", ".join(f"{name} {cpu:.1f}" for name, cpu in sorted(total.items(), key=lambda p: -p[1])))
            for name, project in sorted(live.items(), key=lambda p: -sum(c for c, _ in p[1].stages.values()))[:8]:
                print(f"  {sum(c for c, _ in project.stages.values()):6.1f} с  {Path(name).name}")
        for title, pipeline in ("тела до зависимых", False), ("конвейер", True):
            plan = {name: phases(project, options.cores, pipeline) for name, project in projects.items()}
            print(f"  критический путь, {title}: {max(ranks(projects, plan)[0].values(), default=0):.1f} с")
        rows = [
            ("ядра/3 мест", lambda n: dict(pipeline=False, slots=max(2, n // 3), by_rank=False)),
            ("то же и конвейер", lambda n: dict(pipeline=True, slots=max(2, n // 3), by_rank=False)),
            ("конвейер, свободные ядра", lambda n: dict(pipeline=True, limit=options.limit, by_rank=False)),
            ("и длинный путь первым", lambda n: dict(pipeline=True, limit=options.limit)),
            ("и тела позже объявлений", lambda n: dict(pipeline=True, limit=options.limit, bodies_later=True)),
        ]
        print(f"  {'время, с (занято ядер)':28}" + "".join(f"{name:>14}" for name, _ in machines))
        for title, policy in rows:
            cells = [simulate(projects, options.cores, speeds, **policy(len(speeds))) for _, speeds in machines]
            print(f"  {title:28}" + "".join(f"{f'{t:.1f} ({b:.1f})':>14}" for t, b in cells))


if __name__ == "__main__":
    main()
