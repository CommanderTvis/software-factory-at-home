#!/usr/bin/env python3
"""Рисует HTML-отчёт: чем занята память компилятора от начала компиляции до конца, у стока и у демона sfah.

Слева сток: корень и под ним worktree. Справа воркер демона: корень, затем worktree. Масштаб у всех графиков один,
ширина подписана временем компиляции. Данные готовит mise run profile:areas, формат описан у load().

    report.py --out report.html 'Microsoft.CodeAnalysis.CSharp, правка тела метода=profiling/results/areas/roslyn-body.tsv'
"""

import argparse
import csv
import html
import json
from collections import defaultdict
from pathlib import Path

TITLE = "Память компилятора C#: сток и демон sfah"
# Снизу вверх. Цвет закреплён за областью: у серых нет объектов, которые можно переиспользовать.
AREAS = {
    "runtime": "Код, JIT и память вне кучи",
    "text": "Тексты и зелёные узлы",
    "trees": "Синтаксические деревья",
    "metadata": "Метаданные ссылок",
    "symbols": "Символы исходников",
    "bodies": "Тела методов: связывание и анализ",
    "emit": "IL, PDB и буферы записи",
    "live": "Живые объекты, состав ещё не измерен",
    "other": "Остальные живые объекты",
    "garbage": "Мусор и пустая куча",
}
STOCK = ("Сток, корень", ["stock-root"])
SHARED = ("Сток, worktree, сервер компилятора общий с корнем", ["stock-worktree"])
FIGURES = [
    ("Проверка правки", "sfah check не пишет DLL и не запускает анализаторы, сток делает и то и другое.",
     [STOCK, SHARED], ("Демон sfah, проверка", ["sfah-root", "sfah-worktree"])),
    ("Равная работа: сток без анализаторов и записи DLL", "",
     [("Сток, корень", ["stock-root-noemit"]), ("Сток, worktree", ["stock-worktree-noemit"])],
     ("Демон sfah, проверка", ["sfah-root", "sfah-worktree"])),
    ("Сборка DLL", "Обе стороны пишут DLL и запускают анализаторы.",
     [STOCK, SHARED], ("Демон sfah, сборка", ["sfah-build-root", "sfah-build-worktree"])),
]
PAD, AXIS, GAP, WIDTH, PLOT = 16, 44, 56, 1180, 230


def load(path):
    """Длинная таблица: scenario, ms, phase, area, mb, shared_mb. Рядом .summary.tsv: scenario, seconds, runs, peak_mb..."""
    scenarios = defaultdict(lambda: {"moments": {}, "summary": {}})
    with path.open() as lines:
        for row in csv.DictReader(lines, delimiter="\t"):
            if row["area"] not in AREAS:
                raise SystemExit(f"{path}: неизвестная область {row['area']}")
            moment = scenarios[row["scenario"]]["moments"].setdefault(float(row["ms"]), {"phase": row["phase"], "mb": {}, "shared": {}})
            moment["mb"][row["area"]] = float(row["mb"])
            moment["shared"][row["area"]] = min(float(row["shared_mb"] or 0), float(row["mb"]))
    with path.with_suffix(".summary.tsv").open() as lines:
        for row in csv.DictReader(lines, delimiter="\t"):
            if row["scenario"] in scenarios:
                scenarios[row["scenario"]]["summary"] = row
    for name, scenario in scenarios.items():
        if not scenario["summary"]:
            raise SystemExit(f"{path}: нет сводки для {name}")
        moments = [(ms / 1000, moment) for ms, moment in sorted(scenario["moments"].items())]
        # Состав снят отдельными запусками, поэтому ход растянут до медианы времени.
        seconds = float(scenario["summary"]["seconds"])
        last = moments[-1][0] or 1
        scenario.update(moments=[(at * seconds / last, moment) for at, moment in moments], seconds=seconds)
        scenario["peak"] = max(scenario["moments"], key=lambda m: total(m[1]))
    return dict(scenarios)


def total(moment):
    return sum(moment["mb"].values())


def number(value, digits=0):
    return f"{value:,.{digits}f}".replace(",", " ").replace(".", ",").replace("-", "−")


def seconds(value):
    return number(value, 0 if value >= 100 else 1 if value >= 1 else 2) + " с"


def ticks(top):
    step = next(s for s in (50, 100, 200, 250, 500, 1000, 2000) if top / s <= 6)
    return range(0, int(top) + 1, step)


def text(x, y, value, style="", anchor="start"):
    return f'<text class="{style}" x="{x:.1f}" y="{y:.1f}" text-anchor="{anchor}">{html.escape(value)}</text>'


def line(style, x1, y1, x2, y2, extra=""):
    return f'<line class="{style}" x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}"{extra}/>'


def panel(data, names, left, top, sx, sy, height, limit):
    """График одного процесса: сценарии идут подряд, под каждым выносная линия с временем."""
    base = top + height
    known = [name for name in names if name in data]
    width = sum(data[name]["seconds"] for name in known) * sx
    parts = []
    for mb in ticks(limit):
        y = base - mb * sy
        parts += [line("grid", left, y, left + max(width, 150), y), text(left - 6, y + 4, number(mb), "tick", "end")]
    parts.append(text(left - 6, top - 10, "МБ", "tick", "end"))
    if not known:
        parts.append(f'<rect class="missing" x="{left}" y="{top}" width="150" height="{height}"/>')
        parts.append(text(left + 75, top + height / 2, "ещё не измерено", "label", "middle"))
        return parts, []
    zones, x0 = [], left
    for name in known:
        scenario = data[name]
        moments = scenario["moments"]
        xs = [x0 + at * sx for at, _ in moments]
        floor = [0.0] * len(moments)
        for area in AREAS:
            values = [m["mb"].get(area, 0) for _, m in moments]
            if not any(values):
                continue
            ceiling = [f + v for f, v in zip(floor, values)]
            shared = [f + m["shared"].get(area, 0) for f, (_, m) in zip(floor, moments)]

            def shape(style, low, high):
                points = [(x, base - v * sy) for x, v in zip(xs, high)] + [(x, base - v * sy) for x, v in zip(reversed(xs), reversed(low))]
                return f'<path class="{style}" style="fill:var(--{area})" d="M' + "L".join(f"{x:.1f},{y:.1f}" for x, y in points) + 'Z"/>'

            parts.append(shape("area", floor, ceiling))
            if any(m["shared"].get(area, 0) for _, m in moments):
                parts.append(shape("shared", floor, shared).replace(f"var(--{area})", "url(#shared)"))
            floor = ceiling
        x1 = x0 + scenario["seconds"] * sx
        at, peak = scenario["peak"]
        px, py = x0 + at * sx, base - total(peak) * sy
        parts.append(f'<circle class="peak" cx="{px:.1f}" cy="{py:.1f}" r="3"/>')
        # Подпись пика не выходит за свой сценарий, если он достаточно широк.
        half = 34
        parts.append(text(min(max(px, x0 + half), max(x1 - half, x0 + half)), py - 8, number(total(peak)) + " МБ", "value", "middle"))
        # Выносная линия с временем.
        dim = base + 14
        parts += [line("extension", edge, base + 2, edge, dim + 4) for edge in (x0, x1)]
        if x1 - x0 > 16:
            parts.append(line("arrow", x0 + 1, dim, x1 - 1, dim, ' marker-start="url(#head)" marker-end="url(#head)"'))
        middle = (x0 + x1) / 2
        parts.append(text(middle, dim + 17, seconds(scenario["seconds"]), "value", "middle"))
        if len(names) > 1:
            parts.append(text(middle, dim + 32, "корень" if name.endswith("root") else "worktree", "label", "middle"))
        zones.append({"x0": x0, "x1": x1, "top": top, "base": base, "moments": [
            [round(x, 1), round(at, 2), m["phase"], {a: round(v, 1) for a, v in m["mb"].items()}] for x, (at, m) in zip(xs, moments)]})
        x0 = x1
    parts.append(line("axis", left, base, left + width, base))
    return parts, zones


def breakdown(data, columns, left, top):
    """Легенда и числа на пике каждого сценария: видно, какая область дала разницу."""
    parts = [text(left, top, "На пике, МБ", "th")]
    right = [left + 292 + i * 76 for i in range(len(columns))]
    for x, (label, _) in zip(right, columns):
        for i, word in enumerate(label.split("|")):
            parts.append(text(x, top - 14 * (len(label.split("|")) - 1 - i), word, "th", "end"))
    y = top + 8
    used = [a for a in AREAS if any(m["mb"].get(a) for s in data.values() for _, m in s["moments"])]
    for area in reversed(used):
        parts += [line("rule", left, y, right[-1], y), f'<rect x="{left}" y="{y + 6}" width="11" height="11" rx="1" style="fill:var(--{area})"/>',
                  text(left + 18, y + 16, AREAS[area], "legend")]
        parts += [text(x, y + 16, number(data[n]["peak"][1]["mb"].get(area, 0)) if n in data else "—", "cell", "end") for x, (_, n) in zip(right, columns)]
        y += 23
    parts += [line("axis", left, y, right[-1], y), text(left, y + 17, "Всего", "name")]
    parts += [text(x, y + 17, number(total(data[n]["peak"][1])) if n in data else "—", "name", "end") for x, (_, n) in zip(right, columns)]
    if any(any(m["shared"].values()) for s in data.values() for _, m in s["moments"]):
        parts += [f'<rect x="{left}" y="{y + 32}" width="11" height="11" style="fill:var(--text)"/>',
                  f'<rect class="swatch" x="{left}" y="{y + 32}" width="11" height="11" style="fill:url(#shared)"/>',
                  text(left + 18, y + 42, "штриховка: уже занято корнем, worktree это только читает", "legend")]
    return parts, y + 50


def figure(data, lefts, right):
    stock = [name for _, names in lefts for name in names]
    everything = [name for name in stock + right[1] if name in data]
    limit = max(total(data[name]["peak"][1]) for name in everything) * 1.08
    wide = max([data[n]["seconds"] for n in stock if n in data], default=0)
    daemon = sum(data[n]["seconds"] for n in right[1] if n in data)
    # Место без данных занимает 150 точек.
    free = WIDTH - 2 * PAD - 2 * AXIS - GAP
    sx = min((free - (0 if daemon else 150)) / (wide + daemon), 560 / wide if wide else free)
    sy = PLOT / limit
    left, other = PAD + AXIS, PAD + 2 * AXIS + GAP + max(wide * sx, 150)
    parts, zones, y = [], [], 34
    for title, names in lefts:
        parts.append(text(left, y, title, "name"))
        drawn, found = panel(data, names, left, y + 24, sx, sy, PLOT, limit)
        parts, zones = parts + drawn, zones + found
        y += 24 + PLOT + 72
    parts.append(text(other, 34, right[0], "name"))
    drawn, found = panel(data, right[1], other, 58, sx, sy, PLOT, limit)
    parts, zones = parts + drawn, zones + found
    columns = [("Сток|корень", stock[0]), ("Сток|worktree", stock[1]), ("sfah|корень", right[1][0]), ("sfah|worktree", right[1][1])]
    drawn, bottom = breakdown(data, columns, other - AXIS + 8, 58 + PLOT + 96)
    height = max(y - 20, bottom)
    width = max(WIDTH, other - AXIS + 8 + 292 + 3 * 76 + PAD)
    head = (f'<svg xmlns="http://www.w3.org/2000/svg" class="bench" viewBox="0 0 {width:.0f} {height:.0f}" width="100%" role="img" '
            f'aria-label="Области памяти компилятора по времени"><defs>'
            '<marker id="head" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">'
            '<path d="M0,0 L10,5 L0,10 z" class="arrowhead"/></marker>'
            '<pattern id="shared" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)">'
            '<rect width="3" height="6" class="hatch"/></pattern></defs>'
            f'<rect class="bg" width="{width:.0f}" height="{height:.0f}"/>')
    return head + "".join(parts + drawn) + '<line class="cursor" visibility="hidden"/></svg>', zones


def table(data):
    head = ("Сценарий", "Время", "Размах", "Пик, МБ", "Остаётся после, МБ", "Процессор", "Запусков")
    rows = ""
    for name, scenario in data.items():
        s = scenario["summary"]
        cells = (name, seconds(scenario["seconds"]), f"{seconds(float(s['min']))} – {seconds(float(s['max']))}" if s.get("min") else "—", number(total(scenario["peak"][1])),
                 number(float(s["retained_mb"])) if s.get("retained_mb") else "—", seconds(float(s["cpu_s"])) if s.get("cpu_s") else "—", s.get("runs") or "—")
        rows += "<tr>" + "".join(f"<td>{html.escape(c)}</td>" for c in cells) + "</tr>"
    return f'<div class="table-wrap"><table><thead><tr>{"".join(f"<th>{h}</th>" for h in head)}</tr></thead><tbody>{rows}</tbody></table></div>'


LIGHT = ("--bg:#fff;--fg:#1c1c1e;--muted:#6b6b70;--line:#d9d9de;--runtime:#77777f;--text:#257de0;--trees:#f47230;--metadata:#00b894;"
         "--symbols:#f2a600;--bodies:#ee7fac;--emit:#008a17;--live:#6a4ce2;--other:#a9a9b0;--garbage:#dedee3")
DARK = ("--bg:#161618;--fg:#ececee;--muted:#9a9aa1;--line:#333338;--runtime:#8a8a92;--text:#338ced;--trees:#e76624;--metadata:#00a888;"
        "--symbols:#d28e05;--bodies:#e24d8b;--emit:#0aac23;--live:#9887ef;--other:#66666e;--garbage:#3a3a40")
STYLE = """:root{color-scheme:light dark;LIGHT}
@media(prefers-color-scheme:dark){:root{DARK}}
body,.bench text{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Helvetica,Arial,sans-serif}
body{background:var(--bg);color:var(--fg);margin:32px;max-width:1240px;font-size:14px;line-height:1.45}
h1{font-size:20px;margin:0 0 4px}h2{font-size:16px;margin:36px 0 2px}h3{font-size:14px;margin:20px 0 2px}p{margin:4px 0;max-width:75ch}.note{color:var(--muted)}
.bench{display:block;margin-top:8px}.bench text{fill:var(--fg);font-size:12px;font-variant-numeric:tabular-nums}.bench .bg{fill:var(--bg)}
.bench .name{font-size:13px;font-weight:600}.bench .value{font-size:13px;font-weight:600}.bench .label,.bench .legend{fill:var(--muted)}
.bench .legend{font-size:11.5px}.bench .tick{font-size:11px;fill:var(--muted)}.bench .th{font-weight:600;fill:var(--muted)}
.bench .area{stroke:var(--fg);stroke-width:.7;stroke-linejoin:round}.bench .shared{stroke:none}.bench .hatch{fill:var(--bg);opacity:.55}
.bench .swatch{stroke:var(--fg);stroke-width:.7}.bench .peak{fill:var(--fg)}
.bench .grid,.bench .rule{stroke:var(--line);stroke-width:1}.bench .axis,.bench .extension,.bench .arrow,.bench .cursor{stroke:var(--fg);stroke-width:1}
.bench .arrowhead{fill:var(--fg)}.bench .missing{fill:none;stroke:var(--muted);stroke-dasharray:4 4}
.table-wrap{max-width:100%;overflow-x:auto}table{border-collapse:collapse;margin-top:16px;white-space:nowrap;font-size:13px;font-variant-numeric:tabular-nums}
td,th{border:1px solid var(--line);padding:5px 12px;text-align:right}td:first-child,th:first-child{text-align:left}th{color:var(--muted);font-weight:500}
#tip{position:fixed;display:none;pointer-events:none;background:var(--bg);border:1px solid var(--line);border-radius:6px;padding:8px 10px;font-size:12px;box-shadow:0 2px 10px #0003}
#tip div{display:flex;gap:8px;justify-content:space-between}#tip i{display:inline-block;width:9px;height:9px;margin-right:6px}""".replace("LIGHT", LIGHT).replace("DARK", DARK)
SCRIPT = """const tip=document.getElementById('tip');
document.querySelectorAll('svg.bench').forEach((svg,i)=>{const cursor=svg.querySelector('.cursor');
const hide=()=>{tip.style.display='none';cursor.setAttribute('visibility','hidden')};
svg.addEventListener('pointerleave',hide);svg.addEventListener('pointermove',e=>{
const p=new DOMPoint(e.clientX,e.clientY).matrixTransform(svg.getScreenCTM().inverse());
const z=ZONES[i].find(z=>p.x>=z.x0&&p.x<=z.x1&&p.y>=z.top-20&&p.y<=z.base);if(!z)return hide();
const m=z.moments.reduce((a,b)=>Math.abs(b[0]-p.x)<Math.abs(a[0]-p.x)?b:a);
for(const [k,v] of Object.entries({x1:m[0],x2:m[0],y1:z.top,y2:z.base,visibility:'visible'}))cursor.setAttribute(k,v);
const f=v=>Math.round(v).toLocaleString('ru');const sum=Object.values(m[3]).reduce((a,b)=>a+b,0);tip.replaceChildren();
const row=(name,value,color)=>{const d=document.createElement('div'),s=document.createElement('span'),b=document.createElement('b');
if(color){const c=document.createElement('i');c.style.background='var(--'+color+')';s.append(c)}s.append(name);b.textContent=value;d.append(s,b);tip.append(d)};
row(m[1].toLocaleString('ru')+' с, '+m[2],f(sum)+' МБ');for(const [a,name] of Object.entries(AREAS).reverse())if(m[3][a]>=.5)row(name,f(m[3][a]),a);
tip.style.display='block';const r=tip.getBoundingClientRect();
tip.style.left=Math.min(e.clientX+14,innerWidth-r.width-8)+'px';tip.style.top=Math.min(e.clientY+14,innerHeight-r.height-8)+'px'})});"""


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("subject", nargs="+", help="подпись=таблица.tsv")
    parser.add_argument("--note", action="append", default=[], help="строка под заголовком: машина, SDK, оговорки")
    parser.add_argument("--out", type=Path, default=Path("report.html"))
    options = parser.parse_args()
    body, zones = "", []
    for spec in options.subject:
        label, _, path = spec.rpartition("=")
        data = load(Path(path))
        body += f"<h2>{html.escape(label)}</h2>"
        for i, (title, note, lefts, right) in enumerate(FIGURES):
            # Первая картинка рисуется всегда, с пустыми местами вместо того, что не измерено. Остальные только целиком.
            if i and not all(name in data for _, names in [*lefts, right] for name in names):
                continue
            svg, found = figure(data, lefts, right)
            zones.append(found)
            body += f'<h3>{html.escape(title)}</h3><p class="note">{html.escape(note)}</p>{svg}'
        body += table(data)
    notes = "".join(f'<p class="note">{html.escape(n)}</p>' for n in options.note)
    embedded = json.dumps(zones, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/")
    options.out.write_text(
        f'<!doctype html><html lang="ru"><head><meta charset="utf-8"><title>{TITLE}</title><style>{STYLE}</style></head><body><h1>{TITLE}</h1>{notes}{body}'
        f'<div id="tip"></div><script>const AREAS={json.dumps(AREAS, ensure_ascii=False)},ZONES={embedded};{SCRIPT}</script></body></html>\n')
    print(options.out)


if __name__ == "__main__":
    main()
