// Measurement graph: a thin wrapper around uPlot (wwwroot/lib/uplot, loaded globally).
//
// The server sends series definitions (which unit goes on which axis) and then incremental
// batches of new points. Each series keeps its own timestamps; they are merged onto one time
// axis with uPlot.join when drawing, where "undefined" fills mean "no reading from this series
// at this instant" (line continues) and explicit nulls mean "reading without a value", e.g.
// overload (line breaks).

// Mid-tone colours that read on both the light and dark surfaces.
const PALETTE = ["#3b82f6", "#f59e0b", "#10b981", "#ef4444", "#a855f7", "#06b6d4", "#ec4899", "#84cc16"];

const PREFIXES = [[1e9, "G"], [1e6, "M"], [1e3, "k"], [1, ""], [1e-3, "m"], [1e-6, "µ"], [1e-9, "n"], [1e-12, "p"]];

function prefixFor(magnitude) {
    if (!(magnitude > 0)) return [1, ""];
    for (const p of PREFIXES) if (magnitude >= p[0] * 0.9995) return p;
    return PREFIXES[PREFIXES.length - 1];
}

function withUnit(text, prefix, unit) {
    const u = prefix + unit;
    return u ? `${text} ${u}` : text;
}

// Tick labels for one axis: one shared prefix, and only as many decimals as the step needs.
function formatTicks(splits, unit) {
    if (!splits.length) return [];
    const [factor, prefix] = prefixFor(Math.max(...splits.map(Math.abs)));
    const step = splits.length > 1 ? Math.abs(splits[1] - splits[0]) / factor : 1;
    const decimals = step > 0 ? Math.min(9, Math.max(0, Math.ceil(-Math.log10(step) - 1e-9))) : 0;
    return splits.map(s => withUnit((s / factor).toFixed(decimals), prefix, unit));
}

// Legend / cursor value: 6 significant digits with a prefix.
function formatValue(v, unit) {
    if (v == null) return "—";
    const [factor, prefix] = prefixFor(Math.abs(v));
    return withUnit((v / factor).toPrecision(6), prefix, unit);
}

// Dynamic scaling: fit the visible data with a little headroom. A flat line (a steady supply
// voltage) still gets a sensible span instead of collapsing.
function fitRange(u, min, max) {
    if (min == null || max == null) return [0, 1];
    if (min === max) {
        const d = Math.abs(min) * 1e-3 || 1e-9;
        return [min - d, max + d];
    }
    const pad = (max - min) * 0.08;
    return [min - pad, max + pad];
}

// The theme lives in CSS custom properties defined with light-dark(); read them back
// resolved by styling a probe element with each one.
function themeColors(host) {
    const probe = document.createElement("span");
    probe.style.display = "none";
    host.appendChild(probe);
    const read = name => {
        probe.style.color = `var(${name})`;
        return getComputedStyle(probe).color;
    };
    const colors = { text: read("--muted"), grid: read("--border"), font: getComputedStyle(host).fontFamily };
    probe.remove();
    return colors;
}

class Graph {
    constructor(host) {
        this.host = host;
        this.defs = [];
        this.axes = [];
        this.data = new Map(); // key -> { t: number[], v: (number|null)[] }
        this.retention = null; // seconds, or null for all
        this.zoomed = false;
        this.chart = null;
        this.drawPending = false;

        this.resizeObserver = new ResizeObserver(() => this.resize());
        this.resizeObserver.observe(host);
        this.media = matchMedia("(prefers-color-scheme: dark)");
        this.onTheme = () => this.rebuild();
        this.media.addEventListener("change", this.onTheme);
    }

    // defs: [{ key, label, unit, color, axis }], axes: [unit, unit?]. Replaces all data for
    // the given series too (full: [{ key, t, v }]).
    setSeries(defs, axes, full, retention) {
        this.defs = defs;
        this.axes = axes;
        this.data = new Map(defs.map(d => [d.key, { t: [], v: [] }]));
        this.zoomed = false;
        this.retention = retention;
        this.ingest(full);
        this.rebuild();
    }

    append(batch, retention) {
        this.retention = retention;
        this.ingest(batch);
        this.scheduleDraw();
    }

    ingest(batch) {
        for (const b of batch || []) {
            const s = this.data.get(b.key);
            if (!s) continue;
            for (let i = 0; i < b.t.length; i++) {
                s.t.push(b.t[i]);
                s.v.push(b.v[i]);
            }
        }
        if (this.retention != null) {
            const cutoff = Date.now() / 1000 - this.retention;
            for (const s of this.data.values()) {
                let n = 0;
                while (n < s.t.length && s.t[n] < cutoff) n++;
                if (n) { s.t.splice(0, n); s.v.splice(0, n); }
            }
        }
    }

    joined() {
        if (!this.defs.length) return [[]];
        const tables = this.defs.map(d => {
            const s = this.data.get(d.key);
            return [s.t, s.v];
        });
        // Mode 1 keeps explicit nulls as gaps.
        return uPlot.join(tables, tables.map(() => [1]));
    }

    size() {
        const w = Math.max(200, this.host.clientWidth);
        return { width: w, height: Math.max(220, Math.min(420, Math.round(w * 0.32))) };
    }

    rebuild() {
        this.chart?.destroy();
        this.chart = null;
        this.host.replaceChildren();
        if (!this.defs.length) return;

        const c = themeColors(this.host);
        const font = `12px ${c.font}`;
        const axisSize = (u, values) => values ? Math.max(...values.map(v => v.length)) * 7 + 22 : 50;

        const scales = { x: { time: true } };
        for (const unit of this.axes) scales["u:" + unit] = { auto: true, range: fitRange };

        const opts = {
            ...this.size(),
            scales,
            legend: { live: true },
            cursor: { drag: { x: true, y: false } },
            series: [
                {},
                ...this.defs.map(d => ({
                    label: d.label,
                    scale: "u:" + d.unit,
                    stroke: PALETTE[d.color % PALETTE.length],
                    width: 1.5,
                    spanGaps: false,
                    points: { size: 4 },
                    value: (u, v) => formatValue(v, d.unit),
                })),
            ],
            axes: [
                { stroke: c.text, font, grid: { stroke: c.grid, width: 1 }, ticks: { stroke: c.grid, width: 1 } },
                ...this.axes.map((unit, i) => ({
                    scale: "u:" + unit,
                    side: i === 0 ? 3 : 1,
                    stroke: c.text,
                    font,
                    size: axisSize,
                    values: (u, splits) => formatTicks(splits, unit),
                    grid: { show: i === 0, stroke: c.grid, width: 1 },
                    ticks: { stroke: c.grid, width: 1 },
                })),
            ],
            hooks: {
                setSelect: [u => { if (u.select.width > 0) this.zoomed = true; }],
            },
        };

        this.chart = new uPlot(opts, this.joined(), this.host);
        // uPlot's own double-click handler resets the zoom; follow it here.
        this.chart.over.addEventListener("dblclick", () => { this.zoomed = false; });
    }

    scheduleDraw() {
        if (this.drawPending) return;
        this.drawPending = true;
        requestAnimationFrame(() => {
            this.drawPending = false;
            this.draw();
        });
    }

    draw() {
        const u = this.chart;
        if (!u) return;
        if (this.zoomed) {
            // Keep the user's zoom while new points arrive; y still refits to what's visible.
            const { min, max } = u.scales.x;
            u.setData(this.joined(), false);
            u.setScale("x", { min, max });
        } else {
            u.setData(this.joined());
        }
    }

    resize() {
        this.chart?.setSize(this.size());
    }

    dispose() {
        this.resizeObserver.disconnect();
        this.media.removeEventListener("change", this.onTheme);
        this.chart?.destroy();
        this.chart = null;
    }
}

export function create(host) {
    // Kept on the element for debugging from the browser console.
    return host.graph = new Graph(host);
}
