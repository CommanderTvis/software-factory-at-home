using System.Globalization;
using System.Text;

namespace MemProfile;

/// <summary>
/// Рисует ход памяти по фазам: <c>chart выход.svg "заголовок" timeline.tsv live.tsv ["заголовок" timeline.tsv live.tsv]</c>.
/// Живое измерено в отдельном запуске со сборками мусора на границах фаз, поэтому его точки привязаны к границам, а не ко времени.
/// </summary>
internal static class Chart
{
    private const int Width = 960, PanelHeight = 170, Left = 62, Right = 150, Top = 78, Gap = 74;

    // Короткие фазы подписывать негде, их названия перечислены в таблице фаз.
    private static readonly Dictionary<string, string> Names = new()
    {
        ["parse"] = "parsing", ["declarations"] = "declarations", ["generators"] = "generators", ["methods"] = "method bodies",
        ["docs+usings"] = "analyzers", ["metadata+il"] = "IL", ["tables"] = "tables", ["ref:metadata+il"] = "ref",
    };

    private sealed record Sample(double Time, string Phase, double Os, double Gc);

    /// <summary>Возвращает SVG. <paramref name="inputs"/> — тройки: заголовок, timeline.tsv, live.tsv.</summary>
    public static string Draw(IReadOnlyList<string> inputs)
    {
        var panels = new List<(string Title, Sample[] Samples, List<(double Time, double Live)> Live)>();
        for (var i = 0; i + 2 < inputs.Count; i += 3)
        {
            var samples = File.ReadLines(inputs[i + 1]).Skip(1).Select(l => l.Split('\t'))
                .Select(c => new Sample(Number(c[0]) / 1000, c[1], (Number(c[14]) + Number(c[16])) / 1048576, Number(c[4]) / 1048576)).ToArray();
            // Конец n-й фазы в запуске live — это конец n-й фазы на временной шкале.
            var ends = samples.Where((s, n) => n + 1 < samples.Length && samples[n + 1].Phase != s.Phase).Select(s => s.Time).ToArray();
            var live = File.ReadLines(inputs[i + 2]).Skip(1).Select(l => l.Split('\t')).Take(ends.Length)
                .Select((c, n) => (ends[n], Number(c[2]) / 1048576)).ToList();
            panels.Add((inputs[i], samples, live));
        }

        var height = Top + panels.Count * (PanelHeight + Gap) - 20;
        var maximum = Math.Ceiling(panels.Max(p => p.Samples.Max(s => s.Os)) / 200) * 200;
        var time = panels.Max(p => p.Samples[^1].Time);
        double X(double t) => Left + t / time * (Width - Left - Right);
        var svg = new StringBuilder($"""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {Width} {height}" font-family="system-ui, sans-serif" font-size="12">
            <rect width="{Width}" height="{height}" fill="#ffffff"/>
            <text x="{Left}" y="24" font-size="16" font-weight="600" fill="#191919">Compilation memory by phase, MB</text>

            """);
        var legend = Left;
        foreach (var (name, color, length) in new[] { ("process memory (OS)", "#257de0", 190), ("held by the garbage collector", "#f47230", 210), ("live objects at phase boundaries", "#00b894", 0) })
        {
            svg.AppendLine($"""<line x1="{legend}" x2="{legend + 18}" y1="44" y2="44" stroke="{color}" stroke-width="2"/><text x="{legend + 24}" y="48" fill="#666666">{name}</text>""");
            legend += length;
        }

        for (var p = 0; p < panels.Count; p++)
        {
            var (title, samples, live) = panels[p];
            var top = Top + p * (PanelHeight + Gap) + 16;
            double Y(double mb) => top + PanelHeight - mb / maximum * PanelHeight;
            svg.AppendLine($"""<text x="{Left}" y="{top - 14}" font-weight="600" fill="#191919">{title}</text>""");
            for (var mb = 0; mb <= maximum; mb += 400)
                svg.AppendLine(F($"""<line x1="{Left}" x2="{Width - Right}" y1="{Y(mb):F1}" y2="{Y(mb):F1}" stroke="#e6e6e6"/><text x="{Left - 8}" y="{Y(mb) + 4:F1}" text-anchor="end" fill="#666666">{mb}</text>"""));

            var start = 0;
            for (var i = 1; i <= samples.Length; i++)
            {
                if (i < samples.Length && samples[i].Phase == samples[start].Phase)
                    continue;
                var (from, to) = (X(samples[start].Time), X(samples[Math.Min(i, samples.Length - 1)].Time));
                if (to - from > 14)
                    svg.AppendLine(F($"""<line x1="{from:F1}" x2="{from:F1}" y1="{top}" y2="{top + PanelHeight + 4}" stroke="#cccccc" stroke-dasharray="2 3"/>"""));
                if (Names.TryGetValue(samples[start].Phase, out var label) && to - from > label.Length * 6.5)
                    svg.AppendLine(F($"""<text x="{(from + to) / 2:F1}" y="{top + PanelHeight + 17}" text-anchor="middle" fill="#666666">{label}</text>"""));
                start = i;
            }
            svg.AppendLine(F($"""<text x="{X(samples[^1].Time):F1}" y="{top + PanelHeight + 32}" text-anchor="end" fill="#666666">{samples[^1].Time:F0} s</text>"""));

            Line(samples.Select(s => (X(s.Time), Y(s.Os))), "#257de0");
            Line(samples.Select(s => (X(s.Time), Y(s.Gc))), "#f47230");
            Line(live.Select(l => (X(l.Time), Y(l.Live))), "#00b894");
            foreach (var (t, mb) in live)
                svg.AppendLine(F($"""<circle cx="{X(t):F1}" cy="{Y(mb):F1}" r="4" fill="#00b894" stroke="#ffffff" stroke-width="2"><title>{mb:F0} MB live</title></circle>"""));
            var peak = samples.MaxBy(s => s.Os)!;
            var alive = live.MaxBy(l => l.Live);
            svg.AppendLine(F($"""<text x="{Width - Right + 10}" y="{Y(peak.Os) + 4:F1}" fill="#191919">OS peak {peak.Os:F0}</text>"""));
            svg.AppendLine(F($"""<text x="{Width - Right + 10}" y="{Y(alive.Live) + 4:F1}" fill="#191919">live peak {alive.Live:F0}</text>"""));

            void Line(IEnumerable<(double X, double Y)> points, string color) =>
                svg.AppendLine($"""<polyline fill="none" stroke="{color}" stroke-width="2" stroke-linejoin="round" points="{string.Join(' ', points.Select(q => F($"{q.X:F1},{q.Y:F1}")))}"/>""");
        }
        svg.AppendLine("</svg>");
        return svg.ToString().ReplaceLineEndings("\n");
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
