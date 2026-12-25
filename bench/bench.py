#!/usr/bin/env python3
"""Стенд: время, CPU, память и диск сборки C# в N worktree одновременно.

Все процессы замера, включая серверы сборки, живут в одной cgroup с пределом памяти.
Нужны Linux с cgroup v1 (память и cpuacct) и права root. Как читать числа, сказано в bench/README.md.
"""

import argparse
import datetime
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
VARIANTS = {
    "stock": ["shared", "per-worktree", "no-server", "project"],
    "sfah": ["check", "build"],
}
COLUMNS = (
    "time repo compiler variant n session round step status wall_s cpu_s "
    "mem_peak_mb total_peak_mb mem_after_mb disk_mb steal_pct walls_s"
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


class Session:
    """Один прогон: чистые worktree, свежие серверы, затем шаги по порядку. Серверы живут до конца прогона."""

    def __init__(self, options, cgroup, repo, variant, n, number, out):
        self.options, self.cgroup, self.repo, self.variant = options, cgroup, repo, variant
        self.n, self.number, self.out = n, number, out
        # При большом N замеров и так много: в каждом круге их N.
        self.rounds = options.rounds if options.rounds is not None else 3 if n <= 2 else 2 if n <= 4 else 1
        self.logs = options.work / "logs"
        self.logs.mkdir(exist_ok=True)
        self.env = os.environ | {"NuGetAudit": "false", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"} | repo.env
        if options.compiler == "sfah":
            self.env |= {
                "SFAH_HOME": str(options.work / "sfah-home"),
                # Сюда sfah link кладёт импорт MSBuild. Настройки пользователя не меняются.
                "XDG_DATA_HOME": str(options.work / "sfah-data"),
            }

    def command(self, number, target):
        if self.options.compiler == "sfah" and self.variant == "check":
            return [self.options.sfah, "check", target]
        command = ["dotnet", "build", target, "-tl:off", "-v:q", "-clp:ErrorsOnly"]
        if self.options.compiler == "sfah":
            return command
        return command + {
            "shared": ["-p:SharedCompilationId=sfah-bench"],
            "project": ["-p:SharedCompilationId=sfah-bench"],
            "per-worktree": [f"-p:SharedCompilationId=sfah-bench-{number}"],
            "no-server": ["-p:UseSharedCompilation=false"],
        }[self.variant]

    def target(self, step):
        if self.variant != "project":
            return self.repo.solution
        return (self.repo.root if step in ("root-body", "root-api", "undo") else self.repo.leaf)["project"]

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
        self.cgroup.reset_total()
        oom, cpu, (stolen, ticks) = self.cgroup.oom_kills(), self.cgroup.cpu(), steal()
        with Sampler(self.cgroup) as sampler:
            walls, codes = self.run_all(self.target(step))
        cpu, (stolen2, ticks2) = self.cgroup.cpu() - cpu, steal()
        total = self.cgroup.total_peak()
        after = self.cgroup.memory()
        if "timeout" in codes:
            status = "timeout"
        elif self.cgroup.oom_kills() > oom:
            status = "oom"
        else:
            status = "ok" if not any(codes) else "failed"
        self.disk = allocated_mb(self.repo.tree(1)) - self.sources if step == "first" else 0
        self.record(round_, step, status, walls, cpu, sampler.peak, total, after, self.disk,
                    100 * (stolen2 - stolen) / max(1, ticks2 - ticks))
        if status == "failed":
            number = next(i for i, code in enumerate(codes, 1) if code)
            print((self.logs / f"{self.repo.name}-w{number}.log").read_text()[-2000:], file=sys.stderr)
        return status

    def record(self, round_, step, status, walls, cpu=0, peak=0, total=0, after=0, disk=0, stolen=0):
        row = [
            datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            self.repo.name, self.options.compiler, self.variant, self.n, self.number, round_, step, status,
            f"{max(walls, default=0):.2f}", f"{cpu:.2f}", f"{peak:.0f}", f"{total:.0f}", f"{after:.0f}",
            f"{disk:.0f}" if disk else "-", f"{stolen:.1f}", ";".join(f"{wall:.2f}" for wall in walls),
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


def header(options):
    def value(command):
        return subprocess.run(command, capture_output=True, text=True).stdout.strip()

    model = re.search(r"model name\s*: (.*)", Path("/proc/cpuinfo").read_text())[1]
    ram = int(re.search(r"MemTotal: +(\d+)", Path("/proc/meminfo").read_text())[1]) // 1024
    return (
        f"# {model}, ядер {os.cpu_count()}, ОЗУ {ram} МБ, предел cgroup {options.cap} МБ, "
        f"{os.uname().sysname} {os.uname().release}, SDK {', '.join(l.split()[0] for l in value(['dotnet', '--list-sdks']).splitlines())}\n"
        f"# предел шага {options.limit} с, коммит sfah {value(['git', '-C', str(HERE), 'rev-parse', '--short', 'HEAD'])}\n"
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
    parser.add_argument("--out", type=Path, help="по умолчанию bench/results/<компилятор>.tsv, строки дописываются")
    options = parser.parse_args()
    options.variants = options.variants.split(",") if options.variants else VARIANTS[options.compiler]
    if unknown := set(options.variants) - set(VARIANTS[options.compiler]):
        parser.error(f"нет вариантов {', '.join(sorted(unknown))}, есть {', '.join(VARIANTS[options.compiler])}")
    if options.compiler == "sfah" and not Path(options.sfah).is_file():
        parser.error(f"нет {options.sfah}, соберите: mise run build")
    options.work.mkdir(parents=True, exist_ok=True)
    out = options.out or HERE / "results" / f"{options.compiler}.tsv"
    counts = [int(n) for n in options.n.split(",")]

    cgroup = Cgroup(options.cap)
    try:
        if not out.exists():
            out.write_text(header(options))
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
                        if status in ("oom", "timeout", "disk"):
                            # Дальше будет только хуже: этот вариант с большим N не запускается.
                            stopped.add(variant)
                            print(f"{name} {variant}: остановлен на N={n}, {status}", file=sys.stderr)
    finally:
        cgroup.close()


if __name__ == "__main__":
    main()
