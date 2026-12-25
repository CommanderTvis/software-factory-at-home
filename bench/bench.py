#!/usr/bin/env python3
"""Стенд: время, CPU, память и диск сборки C# в N worktree одновременно.

Все процессы замера, включая серверы сборки, живут в одной cgroup с пределом памяти.
Нужны Linux с cgroup v1 (память и cpuacct) и права root. Как читать числа, сказано в bench/README.md.
"""

import argparse
import datetime
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import threading
import time
import tomllib
from pathlib import Path

HERE = Path(__file__).resolve().parent
MEMORY = Path("/sys/fs/cgroup/memory/sfah-bench")
CPU = Path("/sys/fs/cgroup/cpuacct/sfah-bench")
MB = 1 << 20
SAMPLE = 0.1
STEPS = ["first", "first-warm", "noop", "leaf-body", "root-body", "root-api", "undo"]
# Идут после всех кругов STEPS, поэтому числа прежних шагов остаются сравнимыми с прогонами, где этих ещё не было.
LATE_STEPS = ["leaf-file", "root-file", "leaf-red"]
# После этих шагов в каждом worktree есть вход, которого компилятор не видел: ответ целиком из кэша был бы неверным.
UNSEEN = {"leaf-body", "root-body", "root-api", "leaf-file", "root-file", "leaf-red"}
VARIANTS = {
    "stock": ["shared", "no-analyzers", "per-worktree", "no-server", "project"],
    "sfah": ["check", "build", "project"],
}
COLUMNS = (
    "time repo compiler variant n session round step status wall_s cpu_s "
    "mem_peak_mb total_peak_mb mem_after_mb disk_mb steal_pct walls_s projects cached cache_mb"
).split()


class Cgroup:
    """Одна cgroup на весь запуск: страничный кэш, прочитанный прогревом, остаётся на её счету."""

    def __init__(self, cap_mb):
        for path in (MEMORY, CPU):
            path.mkdir(exist_ok=True)
        self.kill()
        (MEMORY / "memory.limit_in_bytes").write_text(str(cap_mb * MB))

    def enter(self):
        # Вызывается в дочернем процессе до exec, поэтому все потомки тоже попадают в группу.
        for path in (MEMORY, CPU):
            (path / "cgroup.procs").write_text(str(os.getpid()))

    def pids(self):
        return {int(pid) for path in (MEMORY, CPU) for pid in (path / "cgroup.procs").read_text().split()}

    def kill(self):
        deadline = time.monotonic() + 60
        while pids := self.pids():
            for pid in pids:
                try:
                    os.kill(pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            if time.monotonic() > deadline:
                sys.exit(f"процессы стенда не завершаются: {sorted(pids)}")
            time.sleep(0.1)

    def cpu(self):
        return int((CPU / "cpuacct.usage").read_text()) / 1e9

    def memory(self):
        """Память процессов: анонимная и отображённые файлы. Общая страница посчитана один раз."""
        stat = dict(line.split() for line in (MEMORY / "memory.stat").read_text().splitlines())
        return (int(stat["total_rss"]) + int(stat["total_mapped_file"])) / MB

    def oom_kills(self):
        return int(re.search(r"oom_kill (\d+)", (MEMORY / "memory.oom_control").read_text())[1])

    def reset_total(self):
        (MEMORY / "memory.max_usage_in_bytes").write_text("0")

    def total_peak(self):
        """Верхняя граница: вместе со страничным кэшем, который ядро отдаёт по первому требованию."""
        return int((MEMORY / "memory.max_usage_in_bytes").read_text()) / MB

    def close(self):
        self.kill()
        for path in (MEMORY, CPU):
            path.rmdir()


class Sampler:
    def __init__(self, cgroup):
        self.cgroup, self.peak, self.stop = cgroup, 0.0, threading.Event()
        self.thread = threading.Thread(target=self.run)

    def run(self):
        while not self.stop.is_set():
            self.peak = max(self.peak, self.cgroup.memory())
            self.stop.wait(SAMPLE)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        self.thread.join()


def steal():
    fields = [int(x) for x in Path("/proc/stat").read_text().split("\n", 1)[0].split()[1:]]
    return fields[7], sum(fields[:8])


def git(directory, *args):
    subprocess.run(["git", "-C", directory, *args], check=True, stdout=subprocess.DEVNULL)


def allocated_mb(directory):
    return int(subprocess.run(["du", "-sk", directory], check=True, capture_output=True, text=True).stdout.split()[0]) / 1024


def alien_servers(cgroup):
    """Серверы сборки вне стенда забрали бы работу на себя, и она выпала бы из замера."""
    own, found = cgroup.pids(), []
    for entry in Path("/proc").iterdir():
        if entry.name.isdigit() and int(entry.name) not in own:
            try:
                line = (entry / "cmdline").read_bytes().replace(b"\0", b" ").decode(errors="replace")
            except OSError:
                continue
            if "VBCSCompiler" in line or "/nodemode:" in line or "sfah-worker-roslyn" in line:
                found.append(f"{entry.name} {line[:100]}")
    return found


class Repo:
    def __init__(self, name, work):
        config = tomllib.loads((HERE / "repos.toml").read_text())[name]
        self.name, self.solution = name, config["solution"]
        self.leaf, self.root = config["leaf"], config["root"]
        self.env = config.get("env", {})
        self.url, self.commit = config["url"], config["commit"]
        self.main = work / name / "main"

    def prepare(self, count):
        if not (self.main / ".git").exists():
            self.main.mkdir(parents=True)
            git(self.main, "init", "-q")
            git(self.main, "remote", "add", "origin", self.url)
        if subprocess.run(["git", "-C", self.main, "cat-file", "-e", self.commit], stderr=subprocess.DEVNULL).returncode:
            git(self.main, "fetch", "-q", "--depth", "1", "origin", self.commit)
        for number in range(1, count + 1):
            tree = self.tree(number)
            if not (tree / ".git").exists():
                git(self.main, "worktree", "prune")
                git(self.main, "worktree", "add", "-q", "--detach", tree, self.commit)

    def tree(self, number):
        return self.main.parent / f"w{number}"

    def clean(self, number):
        """Возвращает worktree к виду сразу после git worktree add."""
        git(self.tree(number), "reset", "-q", "--hard", self.commit)
        git(self.tree(number), "clean", "-xdfq")

    def original(self, place):
        # Концы строк сохраняются: иначе правка затронула бы весь файл.
        return (self.tree(1) / place["file"]).read_bytes().decode("utf-8")


def insert(text, before, addition):
    before = before.lstrip("\n")
    if text.count(before) != 1:
        sys.exit(f"место правки должно встречаться один раз: {before.strip()[:80]}")
    return text.replace(before, addition + before)


class Editor:
    """Правки разные у каждого worktree и каждого круга: одинаковых входов у агентов не бывает."""

    def __init__(self, repo):
        self.repo = repo
        git(repo.tree(1), "checkout", "-q", "--", ".")
        self.texts = {name: repo.original(getattr(repo, name)) for name in ("leaf", "root")}

    def write(self, tree, place, text):
        (tree / place["file"]).write_bytes(text.encode("utf-8"))

    def body(self, name, token):
        place = getattr(self.repo, name)
        indent = re.match(r"\n*( *)", place["before"])[1]
        return insert(self.texts[name], place["before"], f'{indent}_ = "{token}".Length;\n')

    def apply(self, step, tree, token):
        if step == "leaf-body":
            self.write(tree, self.repo.leaf, self.body("leaf", token))
        elif step in ("root-body", "undo"):
            # Откат возвращает файл к состоянию после root-body: это содержимое компилятор уже видел.
            self.write(tree, self.repo.root, self.body("root", token))
        elif step == "root-api":
            method = (
                "    /// <summary>Добавлено стендом.</summary>\n"
                "    /// <returns>Число.</returns>\n"
                f"    public static int Bench{token}() => 1;\n\n"
            )
            self.write(tree, self.repo.root, insert(self.body("root", token), self.repo.root["api_before"], method))
        elif step in ("leaf-file", "root-file"):
            file = (tree / getattr(self.repo, step.split("-")[0])["file"]).with_name(f"Bench{token}.cs")
            file.write_text(
                "namespace SfahBench;\n\n/// <summary>Добавлено стендом.</summary>\n"
                f"public static class Bench{token}\n{{\n"
                "    /// <summary>Добавлено стендом.</summary>\n    /// <returns>Число.</returns>\n"
                "    public static int Value() => 1;\n}\n"
            )
        elif step == "leaf-red":
            indent = re.match(r"\n*( *)", self.repo.leaf["before"])[1]
            wrong = f'{indent}int wrong{token} = "{token}";\n'
            self.write(tree, self.repo.leaf, insert(self.body("leaf", token), self.repo.leaf["before"], wrong))


class Session:
    """Один прогон: чистые worktree, свежие серверы, затем шаги по порядку. Серверы живут до конца прогона."""

    def __init__(self, options, cgroup, repo, variant, n, number, out):
        self.options, self.cgroup, self.repo, self.variant = options, cgroup, repo, variant
        self.n, self.number, self.out = n, number, out
        # При большом N замеров и так много: в каждом круге их N.
        self.rounds = options.rounds if options.rounds is not None else 3 if n <= 2 else 2 if n <= 4 else 1
        self.logs = options.work / "logs"
        self.logs.mkdir(exist_ok=True)
        # Демон получает настройки по умолчанию, даже если у запускающего заданы свои.
        inherited = {name: value for name, value in os.environ.items() if not name.startswith("SFAH_")}
        self.env = inherited | {"NuGetAudit": "false", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"} | repo.env
        if options.compiler == "sfah":
            self.env |= {
                "SFAH_HOME": str(options.work / "sfah-home"),
                # Сюда sfah link кладёт импорт MSBuild. Настройки пользователя не меняются.
                "XDG_DATA_HOME": str(options.work / "sfah-data"),
            }

    def command(self, number, target):
        if self.options.compiler == "sfah" and self.variant != "build":
            return [self.options.sfah, "check", target]
        command = ["dotnet", "build", target, "-tl:off", "-v:q", "-clp:ErrorsOnly"]
        if self.options.compiler == "sfah":
            return command
        return command + {
            "shared": ["-p:SharedCompilationId=sfah-bench"],
            "no-analyzers": ["-p:SharedCompilationId=sfah-bench", "-p:RunAnalyzers=false"],
            "project": ["-p:SharedCompilationId=sfah-bench"],
            "per-worktree": [f"-p:SharedCompilationId=sfah-bench-{number}"],
            "no-server": ["-p:UseSharedCompilation=false"],
        }[self.variant]

    def target(self, step):
        if self.variant != "project":
            return self.repo.solution
        return (self.repo.root if step.startswith("root") or step == "undo" else self.repo.leaf)["project"]

    def start_daemon(self):
        """Демон запускается явно и до сборок, чтобы подмена csc никогда не поднимала его сама."""
        home = Path(self.env["SFAH_HOME"])
        for path in (home, Path(self.env["XDG_DATA_HOME"])):
            shutil.rmtree(path, ignore_errors=True)
            path.mkdir(parents=True)
        subprocess.Popen(
            [self.options.sfah, "daemon"], env=self.env | {"SFAH_DAEMON": "1"}, cwd=home, preexec_fn=self.cgroup.enter,
            start_new_session=True, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        deadline = time.monotonic() + 10
        while not list(home.glob("run/*.sock")):
            if time.monotonic() > deadline:
                sys.exit("демон sfah не запустился")
            time.sleep(0.05)
        if self.variant == "build":
            subprocess.run([self.options.sfah, "link"], env=self.env, cwd=self.repo.tree(1), check=True,
                           preexec_fn=self.cgroup.enter, stdout=subprocess.DEVNULL)

        daemon = self.status()
        if self.out:
            with open(self.out, "a") as file:
                file.write(f"# демон: бюджет {daemon['memoryBudget'] // MB} МБ, мест {daemon['slots']}\n")

    def status(self):
        """Что демон говорит о себе. Запрос идёт между шагами и в замер не входит."""
        answer = subprocess.run([self.options.sfah, "status", "--json"], env=self.env, cwd=self.repo.tree(1), check=True,
                                capture_output=True, text=True, preexec_fn=self.cgroup.enter).stdout
        return json.loads(answer)["daemon"]

    def log_text(self, number):
        return (self.logs / f"{self.repo.name}-w{number}.log").read_text()

    def daemon_log(self):
        path = Path(self.env["SFAH_HOME"]) / "logs/daemon.log"
        return path.read_text().splitlines() if path.exists() else []

    def judge(self, step, codes, before):
        """Быстрый, но не состоявшийся ответ хуже медленного. Возвращает статус шага, число проектов и взятых из кэша."""
        red = step == "leaf-red"
        good = not any(code != 1 for code in codes) if red else not any(codes)
        if good and red:
            good = all("error CS0029" in self.log_text(number) for number in range(1, self.n + 1))
        if self.options.compiler != "sfah":
            return "ok" if good else "failed", "-", "-"
        if self.variant == "build":
            trees = {tree["root"]: (tree["projects"], tree["cachedProjects"]) for tree in self.status()["worktrees"]}
            old, lines = before
            counts = []
            for number in range(1, self.n + 1):
                root = str(self.repo.tree(number))
                now, then = trees.get(root, (0, 0)), old.get(root, (0, 0))
                counts.append((now[0] - then[0], now[1] - then[1]))
            # Без ответа демона подмена запускает стоковый csc, и сборка проходит, но меряется уже не sfah.
            compiles = [line for line in self.daemon_log()[lines:] if "] compile " in line]
            good = good and all(": код " in line for line in compiles)
            if step in ("first", "first-warm"):
                good = good and len({total for total, _ in counts}) == 1
            # Пропустить csc вправе только сам MSBuild, и только когда ничего не изменилось.
            good = good and (step == "noop" or all(total > 0 for total, _ in counts))
        else:
            found = [re.search(r"; проектов (\d+), из кэша (\d+),", self.log_text(number)) for number in range(1, self.n + 1)]
            if not all(found):
                return "failed", "-", "-"
            counts = [(int(match[1]), int(match[2])) for match in found]
            # Число проектов от правок не зависит, меньшее значит, что часть решения выпала.
            self.expected.setdefault(self.target(step), counts[0][0])
            good = good and all(total == self.expected[self.target(step)] > 0 for total, _ in counts)
        if step in UNSEEN:
            good = good and all(cached < total for total, cached in counts)
        return "ok" if good else "failed", sum(total for total, _ in counts), sum(cached for _, cached in counts)

    def snapshot(self):
        if self.options.compiler != "sfah" or self.variant != "build":
            return None
        trees = {tree["root"]: (tree["projects"], tree["cachedProjects"]) for tree in self.status()["worktrees"]}
        return trees, len(self.daemon_log())

    def run_all(self, target):
        """Запускает сборку во всех worktree сразу. Возвращает время каждой и коды выхода."""
        start, walls, codes, running = time.monotonic(), {}, {}, {}
        for number in range(1, self.n + 1):
            log = open(self.logs / f"{self.repo.name}-w{number}.log", "w")
            running[number] = subprocess.Popen(
                self.command(number, target), cwd=self.repo.tree(number), env=self.env, stdin=subprocess.DEVNULL,
                stdout=log, stderr=subprocess.STDOUT, preexec_fn=self.cgroup.enter,
            )
            log.close()
        while running:
            for number, process in list(running.items()):
                if (code := process.poll()) is not None:
                    walls[number], codes[number] = time.monotonic() - start, code
                    del running[number]
            if running and time.monotonic() - start > self.options.limit:
                self.cgroup.kill()
                for number, process in running.items():
                    process.wait()
                    walls[number], codes[number] = time.monotonic() - start, "timeout"
                break
            time.sleep(0.01)
        return [walls[k] for k in sorted(walls)], [codes[k] for k in sorted(codes)]

    def measure(self, round_, step):
        aliens = alien_servers(self.cgroup)
        if aliens:
            sys.exit("вне стенда работают серверы сборки, остановите их:\n" + "\n".join(aliens))
        before = self.snapshot()
        self.cgroup.reset_total()
        oom, cpu, (stolen, ticks) = self.cgroup.oom_kills(), self.cgroup.cpu(), steal()
        with Sampler(self.cgroup) as sampler:
            walls, codes = self.run_all(self.target(step))
        cpu, (stolen2, ticks2) = self.cgroup.cpu() - cpu, steal()
        total = self.cgroup.total_peak()
        after = self.cgroup.memory()
        projects = cached = "-"
        if "timeout" in codes:
            status = "timeout"
        elif self.cgroup.oom_kills() > oom:
            status = "oom"
        else:
            status, projects, cached = self.judge(step, codes, before)
        self.disk = allocated_mb(self.repo.tree(1)) - self.sources if step == "first" else 0
        self.record(round_, step, status, walls, cpu, sampler.peak, total, after, self.disk,
                    100 * (stolen2 - stolen) / max(1, ticks2 - ticks), projects, cached)
        if status == "failed":
            number = next((i for i, code in enumerate(codes, 1) if code), 1)
            print(f"коды {codes}, вывод w{number}:\n{self.log_text(number)[-2000:]}", file=sys.stderr)
        elif self.options.compiler == "sfah" and status == "ok":
            with open(self.logs / "status.jsonl", "a") as file:
                key = {"repo": self.repo.name, "variant": self.variant, "n": self.n, "session": self.number, "round": round_, "step": step}
                file.write(json.dumps(key | {"daemon": self.status()}) + "\n")
        return status

    def record(self, round_, step, status, walls, cpu=0, peak=0, total=0, after=0, disk=0, stolen=0, projects="-", cached="-"):
        row = [
            datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            self.repo.name, self.options.compiler, self.variant, self.n, self.number, round_, step, status,
            f"{max(walls, default=0):.2f}", f"{cpu:.2f}", f"{peak:.0f}", f"{total:.0f}", f"{after:.0f}",
            f"{disk:.0f}" if disk else "-", f"{stolen:.1f}", ";".join(f"{wall:.2f}" for wall in walls),
            projects, cached, f"{allocated_mb(self.env['SFAH_HOME']):.0f}" if self.options.compiler == "sfah" and walls else "-",
        ]
        line = "\t".join(map(str, row))
        print(line, flush=True)
        if self.out:
            with open(self.out, "a") as file:
                file.write(line + "\n")

    def run(self):
        self.cgroup.kill()
        for number in range(1, self.n + 1):
            self.repo.clean(number)
        self.sources = allocated_mb(self.repo.tree(1))
        self.expected = {}
        editor = Editor(self.repo)
        if self.options.compiler == "sfah":
            self.start_daemon()
        try:
            if (status := self.measure(0, "first")) != "ok":
                return status
            if not self.rounds:
                return "ok"
            for number in range(1, self.n + 1):
                self.repo.clean(number)
            if (status := self.measure(0, "first-warm")) != "ok":
                return status
            for round_ in range(1, self.rounds + 1):
                for step in STEPS[2:]:
                    for number in range(1, self.n + 1):
                        editor.apply(step, self.repo.tree(number), f"S{self.number}R{round_}W{number}")
                    if (status := self.measure(round_, step)) != "ok":
                        return status
                if self.variant == "project":
                    # Откат корня ещё не дошёл до листа. Без этой сборки он попал бы в чужой замер.
                    self.run_all(self.repo.leaf["project"])
            for round_ in range(1, self.rounds + 1):
                for step in LATE_STEPS:
                    for number in range(1, self.n + 1):
                        editor.apply(step, self.repo.tree(number), f"S{self.number}R{round_}W{number}")
                    if (status := self.measure(round_, step)) != "ok":
                        return status
                    if self.variant == "project" and step == "root-file":
                        # Новый файл корня ещё не дошёл до листа, как и откат выше.
                        self.run_all(self.repo.leaf["project"])
                # Исправление ошибки не должно попасть в замер следующего круга.
                for number in range(1, self.n + 1):
                    editor.apply("leaf-body", self.repo.tree(number), f"S{self.number}R{round_}W{number}")
                self.run_all(self.repo.leaf["project"] if self.variant == "project" else self.repo.solution)
            return "ok"
        finally:
            self.cgroup.kill()
            # Место нужно следующему прогону, а он всё равно начнёт с чистых worktree.
            for number in range(1, self.n + 1):
                self.repo.clean(number)

    def fits_disk(self, per_tree_mb):
        """Полный диск портит замер раньше, чем шаг упадёт, поэтому проверка идёт до прогона."""
        free = shutil.disk_usage(self.options.work).free / MB
        if per_tree_mb * self.n < free * 0.95:
            return True
        self.record(0, "first", "disk", [], disk=per_tree_mb)
        return False


def warm_up(options, cgroup, repo):
    """Один прогон без записи: пакеты NuGet скачаны, SDK и пакеты лежат в страничном кэше на счету стенда."""
    subprocess.run(["sync"], check=True)
    Path("/proc/sys/vm/drop_caches").write_text("3")
    quick = argparse.Namespace(**vars(options) | {"rounds": 0})
    session = Session(quick, cgroup, repo, options.variants[0], 1, 0, None)
    status = session.run()
    if status != "ok":
        sys.exit(f"{repo.name}: прогрев закончился со статусом {status}")
    return session.disk


def value(command):
    return subprocess.run(command, capture_output=True, text=True).stdout.strip()


def machine():
    """Начало первой строки файла результатов. По нему отличаются числа разных машин."""
    model = re.search(r"model name\s*: (.*)", Path("/proc/cpuinfo").read_text())[1]
    return f"{model}, ядер {os.cpu_count()}"


def sfah_version():
    """Последний коммит, который менял сам sfah: коммиты стенда и документов числам не мешают."""
    git, code = ["git", "-C", str(HERE.parent)], ["--", "src", "worker", "roslyn", "Cargo.lock"]
    dirty = value([*git, "status", "--porcelain", *code])
    return value([*git, "log", "-1", "--format=%h", *code]) + ("-dirty" if dirty else "")


def header(options):
    ram = int(re.search(r"MemTotal: +(\d+)", Path("/proc/meminfo").read_text())[1]) // 1024
    return (
        f"# {machine()}, ОЗУ {ram} МБ, предел cgroup {options.cap} МБ, "
        f"{os.uname().sysname} {os.uname().release}, SDK {', '.join(l.split()[0] for l in value(['dotnet', '--list-sdks']).splitlines())}\n"
        f"# предел шага {options.limit} с, версия sfah {sfah_version()}\n"
        + "\t".join(COLUMNS) + "\n"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--compiler", choices=VARIANTS, default="stock")
    parser.add_argument("--sfah", default=str(HERE.parent / "artifacts/dist/bin/sfah"), help="программа sfah")
    parser.add_argument("--repos", default="eshop,quartz,orchard")
    parser.add_argument("--variants", help="по умолчанию все варианты компилятора")
    parser.add_argument("--n", default="1,2,4,8,16,30", help="сколько worktree собирать одновременно")
    parser.add_argument("--sessions", type=int, default=1, help="сколько раз повторить всё с чистых worktree")
    parser.add_argument("--rounds", type=int, help="кругов правок в прогоне, по умолчанию 3 при N до 2, 2 при N до 4, дальше 1")
    parser.add_argument("--cap", type=int, default=13312, help="предел памяти стенда, МБ")
    parser.add_argument("--limit", type=float, default=900, help="предел шага, с: дольше считается бесполезно медленным")
    parser.add_argument("--work", type=Path, default=Path(os.environ.get("BENCH_WORK", Path.home() / ".cache/sfah-bench")))
    parser.add_argument("--out", type=Path, help="по умолчанию bench/results/stock.tsv или sfah-<версия>.tsv, строки дописываются")
    options = parser.parse_args()
    options.variants = options.variants.split(",") if options.variants else VARIANTS[options.compiler]
    if unknown := set(options.variants) - set(VARIANTS[options.compiler]):
        parser.error(f"нет вариантов {', '.join(sorted(unknown))}, есть {', '.join(VARIANTS[options.compiler])}")
    if options.compiler == "sfah" and not Path(options.sfah).is_file():
        parser.error(f"нет {options.sfah}, соберите: mise run build")
    options.work.mkdir(parents=True, exist_ok=True)
    out = options.out or HERE / "results" / ("stock.tsv" if options.compiler == "stock" else f"sfah-{sfah_version()}.tsv")
    counts = [int(n) for n in options.n.split(",")]

    cgroup = Cgroup(options.cap)
    try:
        if not out.exists():
            out.write_text(header(options))
        elif "\t".join(COLUMNS) not in (lines := out.read_text().splitlines()):
            sys.exit(f"в {out} другие столбцы, укажите новый файл: --out")
        elif not lines[0].startswith(f"# {machine()},"):
            sys.exit(f"{out} записан на другой машине, укажите новый файл: --out")
        elif options.compiler == "sfah" and not lines[1].endswith(f"версия sfah {sfah_version()}"):
            sys.exit(f"{out} записан другой версией sfah, укажите новый файл: --out")
        for name in options.repos.split(","):
            repo = Repo(name, options.work)
            repo.prepare(max(counts))
            disk = warm_up(options, cgroup, repo)
            stopped = set()
            for n in counts:
                for session in range(1, options.sessions + 1):
                    for variant in options.variants:
                        if variant in stopped:
                            continue
                        run = Session(options, cgroup, repo, variant, n, session, out)
                        status = run.run() if run.fits_disk(disk) else "disk"
                        if status == "failed":
                            sys.exit(f"{name} {variant}, N={n}: шаг не состоялся, числам этого прогона верить нельзя")
                        if status in ("oom", "timeout", "disk"):
                            # Дальше будет только хуже: этот вариант с большим N не запускается.
                            stopped.add(variant)
                            print(f"{name} {variant}: остановлен на N={n}, {status}", file=sys.stderr)
    finally:
        cgroup.close()


if __name__ == "__main__":
    main()
