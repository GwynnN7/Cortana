const SVG_NS = "http://www.w3.org/2000/svg";
const WIDTH = 600;
const HEIGHT = 160;
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
const RETRY_COOLDOWN_MS = 5000;

let instanceCounter = 0;

function pad2(n) {
    return n < 10 ? "0" + n : String(n);
}

function fmtTime(ms) {
    const d = new Date(ms);
    return `${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
}

function fmtDay(ms) {
    const d = new Date(ms);
    return `${pad2(d.getDate())} ${MONTHS[d.getMonth()]}`;
}

function fmtDayTime(ms) {
    return `${fmtDay(ms)} ${fmtTime(ms)}`;
}

function sameLocalDay(aMs, bMs) {
    const a = new Date(aMs);
    const b = new Date(bMs);
    return a.getFullYear() === b.getFullYear()
        && a.getMonth() === b.getMonth()
        && a.getDate() === b.getDate();
}

function fmtNumber(value, maxDecimals) {
    const factor = Math.pow(10, maxDecimals);
    const rounded = Math.round(value * factor) / factor;
    return Object.is(rounded, -0) ? "0" : String(rounded);
}

function coord(value) {
    return value.toFixed(1);
}

function svgEl(tag, attrs = {}) {
    const el = document.createElementNS(SVG_NS, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
    return el;
}

function fallbackGapLimitMs(samples, thinned) {
    const deltas = [];
    for (let i = 1; i < samples.length; i++) {
        const dt = samples[i][0] - samples[i - 1][0];
        if (dt > 0) deltas.push(dt);
    }
    if (deltas.length === 0) return 15 * 60_000;
    deltas.sort((a, b) => a - b);
    const median = deltas[Math.floor(deltas.length / 2)];
    const upper = thinned ? Number.POSITIVE_INFINITY : 3900_000;
    return Math.max(120_000, Math.min(upper, median * 3));
}

function splitChunkIntoSegments(chunk) {
    const samples = chunk.samples;
    if (!samples || samples.length === 0) return [];

    const breaks = Array.isArray(chunk.segmentStarts) && chunk.segmentStarts.length > 0
        ? new Set(chunk.segmentStarts)
        : null;
    const thinned = chunk.points > samples.length;
    const gap = breaks ? 0 : fallbackGapLimitMs(samples, thinned);

    const segments = [[samples[0]]];
    for (let i = 1; i < samples.length; i++) {
        const isBreak = breaks
            ? breaks.has(i)
            : (samples[i][0] - samples[i - 1][0] > gap);
        if (isBreak) segments.push([]);
        segments[segments.length - 1].push(samples[i]);
    }
    return segments;
}

export function create(hostEl, dotNetRef) {
    const uid = ++instanceCounter;
    const gradId = `chart-fill-fluid-${uid}`;

    hostEl.replaceChildren();

    const barEl = document.createElement("div");
    barEl.className = "sensor-history-bar";

    const windowEl = document.createElement("span");
    windowEl.className = "sensor-history-window";

    const nowBtnEl = document.createElement("button");
    nowBtnEl.type = "button";
    nowBtnEl.className = "btn btn-ghost btn-small sensor-history-now";
    nowBtnEl.textContent = "Now";
    nowBtnEl.hidden = true;

    barEl.append(windowEl, nowBtnEl);

    const wrapEl = document.createElement("div");
    wrapEl.className = "chart-wrap chart-empty-window";

    const yAxisEl = document.createElement("div");
    yAxisEl.className = "chart-y";

    const stageEl = document.createElement("div");
    stageEl.className = "chart-stage";
    stageEl.tabIndex = 0;
    stageEl.setAttribute("role", "application");
    stageEl.setAttribute("aria-label", "Interactive history chart. Drag or scroll to pan through time.");

    const svg = svgEl("svg", {
        class: "chart",
        viewBox: `0 0 ${WIDTH} ${HEIGHT}`,
        preserveAspectRatio: "none",
        role: "img",
    });

    const defs = svgEl("defs");
    const grad = svgEl("linearGradient", { id: gradId, x1: 0, x2: 0, y1: 0, y2: 1 });
    grad.append(
        svgEl("stop", { offset: "0%", "stop-color": "var(--accent)", "stop-opacity": "0.35" }),
        svgEl("stop", { offset: "100%", "stop-color": "var(--accent)", "stop-opacity": "0" })
    );
    defs.append(grad);

    const gridGroup = svgEl("g");
    const areaPath = svgEl("path", { fill: `url(#${gradId})` });
    const linePath = svgEl("path", {
        class: "chart-line",
        fill: "none",
        stroke: "var(--accent)",
        "stroke-width": "2",
        "stroke-linejoin": "round",
        "stroke-linecap": "round",
        "vector-effect": "non-scaling-stroke",
    });
    const dotsGroup = svgEl("g");
    svg.append(defs, gridGroup, areaPath, linePath, dotsGroup);

    const emptyLabelEl = document.createElement("span");
    emptyLabelEl.className = "chart-empty-label";
    emptyLabelEl.textContent = "No readings in this period";
    emptyLabelEl.hidden = true;

    const fetchBarEl = document.createElement("span");
    fetchBarEl.className = "chart-fetch-bar";
    fetchBarEl.setAttribute("aria-hidden", "true");
    fetchBarEl.hidden = true;

    stageEl.append(svg, emptyLabelEl, fetchBarEl);
    wrapEl.append(yAxisEl, stageEl);

    const axisEl = document.createElement("div");
    axisEl.className = "chart-axis";
    const axisSpans = [];
    for (let i = 0; i < 5; i++) {
        const span = document.createElement("span");
        axisEl.append(span);
        axisSpans.push(span);
    }

    const legendEl = document.createElement("div");
    legendEl.className = "chart-legend";
    legendEl.hidden = true;

    const minSpan = document.createElement("span");
    const minStrong = document.createElement("strong");
    minSpan.append("min ", minStrong);

    const avgSpan = document.createElement("span");
    const avgStrong = document.createElement("strong");
    avgSpan.append("avg ", avgStrong);

    const maxSpan = document.createElement("span");
    const maxStrong = document.createElement("strong");
    maxSpan.append("max ", maxStrong);

    const countSpan = document.createElement("span");
    countSpan.className = "note";

    legendEl.append(minSpan, avgSpan, maxSpan, countSpan);
    hostEl.append(barEl, wrapEl, axisEl, legendEl);

    const state = {
        disposed: false,
        configured: false,
        metric: "",
        unit: "",
        binary: false,
        hours: 12,
        windowMs: 12 * 3600_000,
        nowMs: 0,
        earliestMs: 0,
        minEndMs: 0,
        maxChunkIndex: 0,
        gapLimitMs: 15 * 60_000,
        viewEndMs: 0,
        targetEndMs: 0,
        displayLow: 0,
        displayHigh: 1,
        targetLow: 0,
        targetHigh: 1,
        yInitialized: false,
        chunks: new Map(),
        inFlight: new Set(),
        failedAt: new Map(),
        mergedSegments: [],
        dragging: false,
        pointerId: null,
        pointerType: "mouse",
        lastClientX: 0,
        lastMoveTime: 0,
        velocityPxPerMs: 0,
        animatingWheel: false,
        rafId: 0,
        lastFrameTime: 0,
    };

    function plotWidth() {
        const rect = svg.getBoundingClientRect();
        return rect.width > 20 ? rect.width : WIDTH;
    }

    function clampEnd(ms) {
        return Math.max(state.minEndMs, Math.min(state.nowMs, ms));
    }

    function isLivePosition(ms) {
        return state.nowMs - ms <= Math.max(1000, state.windowMs * 0.002);
    }

    function rebuildSegments() {
        const ordered = [...state.chunks.entries()].sort((a, b) => b[0] - a[0]);
        const merged = [];

        for (const [, chunk] of ordered) {
            const localSegments = splitChunkIntoSegments(chunk);
            if (localSegments.length === 0) continue;

            const thinned = chunk.points > chunk.samples.length;
            const stitchGapMs = thinned
                ? Math.max(state.gapLimitMs, state.windowMs / 100)
                : state.gapLimitMs;

            for (let s = 0; s < localSegments.length; s++) {
                const seg = localSegments[s];
                if (s === 0 && merged.length > 0) {
                    const prev = merged[merged.length - 1];
                    const lastPt = prev[prev.length - 1];
                    let startIdx = 0;
                    while (startIdx < seg.length && seg[startIdx][0] <= lastPt[0]) startIdx++;
                    if (startIdx >= seg.length) continue;

                    const firstNew = seg[startIdx];
                    if (firstNew[0] - lastPt[0] <= stitchGapMs) {
                        for (let i = startIdx; i < seg.length; i++) prev.push(seg[i]);
                    } else {
                        merged.push(seg.slice(startIdx));
                    }
                } else {
                    merged.push(seg.slice());
                }
            }
        }

        state.mergedSegments = merged;
    }

    function visibleChunkRange(fromMs, toMs) {
        const oldestIdx = Math.min(
            state.maxChunkIndex,
            Math.max(0, Math.floor((state.nowMs - fromMs) / state.windowMs))
        );
        const newestIdx = Math.min(
            state.maxChunkIndex,
            Math.max(0, Math.floor((state.nowMs - toMs + 1) / state.windowMs))
        );
        return [newestIdx, oldestIdx];
    }

    function ensureBufferedChunks() {
        if (!state.configured || state.disposed || !dotNetRef) return;
        const fromMs = state.viewEndMs - state.windowMs;
        const toMs = state.viewEndMs;

        // Prefetch 60% of a window behind and 25% ahead so swipes and wheel turns feel instant.
        const bufferFrom = Math.max(state.earliestMs, fromMs - state.windowMs * 0.6);
        const bufferTo = Math.min(state.nowMs, toMs + state.windowMs * 0.25);
        const [startIdx, endIdx] = visibleChunkRange(bufferFrom, bufferTo);
        const nowPerf = performance.now();

        for (let idx = startIdx; idx <= endIdx; idx++) {
            if (state.chunks.has(idx) || state.inFlight.has(idx)) continue;
            const failed = state.failedAt.get(idx);
            if (failed !== undefined && nowPerf - failed < RETRY_COOLDOWN_MS) continue;

            state.inFlight.add(idx);
            dotNetRef.invokeMethodAsync("RequestChunk", idx).catch(() => {
                state.inFlight.delete(idx);
            });
        }
    }

    function hasVisibleChunkLoading(fromMs, toMs) {
        const [startIdx, endIdx] = visibleChunkRange(fromMs, toMs);
        for (let idx = startIdx; idx <= endIdx; idx++) {
            if (state.inFlight.has(idx)) return true;
        }
        return false;
    }

    function extractVisible(fromMs, toMs) {
        const clippedSegments = [];
        const rawVisibleValues = [];

        for (const seg of state.mergedSegments) {
            if (seg.length === 0) continue;
            if (seg[seg.length - 1][0] < fromMs || seg[0][0] > toMs) continue;

            const out = [];
            for (let i = 0; i < seg.length; i++) {
                const pt = seg[i];
                const t = pt[0];

                if (t < fromMs) {
                    if (i + 1 < seg.length && seg[i + 1][0] >= fromMs) {
                        const next = seg[i + 1];
                        const dt = next[0] - t;
                        if (dt > 0) {
                            const alpha = (fromMs - t) / dt;
                            out.push([fromMs, pt[1] + (next[1] - pt[1]) * alpha, true]);
                        }
                    }
                    continue;
                }

                if (t > toMs) {
                    if (i > 0 && seg[i - 1][0] <= toMs) {
                        const prev = seg[i - 1];
                        const dt = t - prev[0];
                        if (dt > 0) {
                            const alpha = (toMs - prev[0]) / dt;
                            out.push([toMs, prev[1] + (pt[1] - prev[1]) * alpha, true]);
                        }
                    }
                    break;
                }

                out.push([t, pt[1], false]);
                rawVisibleValues.push(pt[1]);
            }

            if (out.length > 0) clippedSegments.push(out);
        }

        return { clippedSegments, rawVisibleValues };
    }

    function computeTargetY(values) {
        if (state.binary) return [0, 1];
        if (values.length === 0) return [state.targetLow, state.targetHigh];

        let minV = values[0];
        let maxV = values[0];
        for (let i = 1; i < values.length; i++) {
            if (values[i] < minV) minV = values[i];
            if (values[i] > maxV) maxV = values[i];
        }
        const margin = maxV - minV < 0.5 ? 0.5 : (maxV - minV) * 0.1;
        return [Math.floor(minV - margin), Math.ceil(maxV + margin)];
    }

    function formatYLabel(value, span) {
        if (state.binary) return value >= 0.5 ? "On" : "Off";
        const decimals = span >= 10 ? 0 : span >= 1 ? 1 : span >= 0.1 ? 2 : 4;
        return fmtNumber(value, decimals);
    }

    function formatStat(value) {
        if (state.binary) return `${Math.round(value * 100)}% on`;
        return `${fmtNumber(value, 1)}${state.unit}`;
    }

    function render(snapY = false) {
        if (!state.configured || state.disposed) return;

        const toMs = state.viewEndMs;
        const fromMs = toMs - state.windowMs;
        const live = isLivePosition(toMs);

        if (live) {
            windowEl.textContent = `${fmtDayTime(fromMs)} → now`;
        } else {
            const endText = sameLocalDay(fromMs, toMs) ? fmtTime(toMs) : fmtDayTime(toMs);
            windowEl.textContent = `${fmtDayTime(fromMs)} → ${endText}`;
        }
        nowBtnEl.hidden = live;

        const { clippedSegments, rawVisibleValues } = extractVisible(fromMs, toMs);
        const loadingVisible = hasVisibleChunkLoading(fromMs, toMs);
        fetchBarEl.hidden = !loadingVisible;

        if (rawVisibleValues.length > 0 || state.binary || !state.yInitialized) {
            const [tLow, tHigh] = computeTargetY(rawVisibleValues);
            state.targetLow = tLow;
            state.targetHigh = tHigh;
            if (snapY || !state.yInitialized || state.binary) {
                state.displayLow = tLow;
                state.displayHigh = tHigh;
                state.yInitialized = true;
            }
        }

        const low = state.displayLow;
        const high = state.displayHigh;
        const span = high > low ? high - low : 1;

        const ticks = state.binary
            ? [1, 0]
            : [0, 1, 2, 3].map(step => high - (span * step) / 3);

        const toX = t => ((t - fromMs) / state.windowMs) * WIDTH;
        const toY = v => HEIGHT - ((Math.max(low, Math.min(high, v)) - low) / span) * HEIGHT;

        // Y-axis ticks & grid lines
        yAxisEl.replaceChildren();
        gridGroup.replaceChildren();
        for (const tick of ticks) {
            const labelSpan = document.createElement("span");
            labelSpan.textContent = formatYLabel(tick, span);
            yAxisEl.append(labelSpan);

            const yCoord = coord(toY(tick));
            gridGroup.append(svgEl("line", {
                x1: 0,
                x2: WIDTH,
                y1: yCoord,
                y2: yCoord,
                stroke: "var(--border)",
                "stroke-width": 1,
            }));
        }

        // Line, area, and isolated single-point dots
        const lineParts = [];
        const areaParts = [];
        dotsGroup.replaceChildren();

        for (const seg of clippedSegments) {
            if (seg.length === 1) {
                if (!seg[0][2]) {
                    dotsGroup.append(svgEl("circle", {
                        cx: coord(toX(seg[0][0])),
                        cy: coord(toY(seg[0][1])),
                        r: 3,
                        fill: "var(--accent)",
                    }));
                }
                continue;
            }

            let trace = "";
            for (let i = 0; i < seg.length; i++) {
                trace += `${i === 0 ? "M" : "L"}${coord(toX(seg[i][0]))},${coord(toY(seg[i][1]))}`;
                if (i + 1 < seg.length) trace += " ";
            }
            lineParts.push(trace);
            const xLast = coord(toX(seg[seg.length - 1][0]));
            const xFirst = coord(toX(seg[0][0]));
            areaParts.push(`${trace} L${xLast},${HEIGHT} L${xFirst},${HEIGHT} Z`);
        }

        linePath.setAttribute("d", lineParts.join(" "));
        areaPath.setAttribute("d", areaParts.join(" "));

        const hasData = clippedSegments.length > 0;
        emptyLabelEl.hidden = hasData || loadingVisible;

        // X-axis labels
        const useDayFormat = state.hours > 30;
        for (let i = 0; i < 5; i++) {
            const moment = fromMs + (state.windowMs * i) / 4;
            axisSpans[i].textContent = useDayFormat ? fmtDay(moment) : fmtTime(moment);
        }

        // Legend
        const chunk0 = state.chunks.get(0);
        if (live && chunk0 && chunk0.points > 0) {
            minStrong.textContent = formatStat(chunk0.min);
            avgStrong.textContent = formatStat(chunk0.average);
            maxStrong.textContent = formatStat(chunk0.max);
            countSpan.textContent = `${chunk0.points} ${chunk0.points === 1 ? "sample" : "samples"}`;
            legendEl.hidden = false;
        } else if (rawVisibleValues.length > 0) {
            let minV = rawVisibleValues[0];
            let maxV = rawVisibleValues[0];
            let sum = 0;
            for (const v of rawVisibleValues) {
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
                sum += v;
            }
            const avgV = sum / rawVisibleValues.length;
            minStrong.textContent = formatStat(minV);
            avgStrong.textContent = formatStat(avgV);
            maxStrong.textContent = formatStat(maxV);
            countSpan.textContent = `${rawVisibleValues.length} ${rawVisibleValues.length === 1 ? "sample" : "samples"}`;
            legendEl.hidden = false;
        } else {
            legendEl.hidden = true;
        }

        // Continue Y smoothing animation if needed
        if (!state.binary && (Math.abs(state.displayLow - state.targetLow) > 0.005 || Math.abs(state.displayHigh - state.targetHigh) > 0.005)) {
            scheduleFrame();
        }
    }

    function scheduleFrame() {
        if (state.rafId || state.disposed) return;
        state.lastFrameTime = performance.now();
        state.rafId = requestAnimationFrame(tick);
    }

    function stopMotion() {
        state.velocityPxPerMs = 0;
        state.animatingWheel = false;
        state.targetEndMs = state.viewEndMs;
    }

    function tick(now) {
        state.rafId = 0;
        if (state.disposed || !state.configured) return;

        const dt = Math.min(48, Math.max(4, now - state.lastFrameTime));
        state.lastFrameTime = now;
        let needMore = false;

        // Touch swipe inertia
        if (!state.dragging && Math.abs(state.velocityPxPerMs) > 0.03) {
            const dx = state.velocityPxPerMs * dt;
            const prev = state.viewEndMs;
            const next = clampEnd(prev - (dx / plotWidth()) * state.windowMs);
            state.viewEndMs = next;
            state.targetEndMs = next;

            if (next === prev) {
                state.velocityPxPerMs = 0;
            } else {
                state.velocityPxPerMs *= Math.pow(0.92, dt / 16);
                if (Math.abs(state.velocityPxPerMs) <= 0.03) state.velocityPxPerMs = 0;
                else needMore = true;
            }
            ensureBufferedChunks();
        }

        // Smooth wheel / jump-to-now glide
        if (!state.dragging && state.animatingWheel) {
            const diff = state.targetEndMs - state.viewEndMs;
            const snapEpsilon = state.windowMs / Math.max(plotWidth() * 2, 1000);
            if (Math.abs(diff) <= snapEpsilon) {
                state.viewEndMs = state.targetEndMs;
                state.animatingWheel = false;
            } else {
                const factor = 1 - Math.pow(0.001, dt / 150);
                state.viewEndMs = clampEnd(state.viewEndMs + diff * factor);
                needMore = true;
            }
            ensureBufferedChunks();
        }

        // Smooth Y-axis scaling
        if (!state.binary) {
            const dLow = state.targetLow - state.displayLow;
            const dHigh = state.targetHigh - state.displayHigh;
            if (Math.abs(dLow) > 0.005 || Math.abs(dHigh) > 0.005) {
                const yFactor = 1 - Math.pow(0.001, dt / 180);
                state.displayLow += dLow * yFactor;
                state.displayHigh += dHigh * yFactor;
                if (Math.abs(state.targetLow - state.displayLow) <= 0.005) state.displayLow = state.targetLow;
                if (Math.abs(state.targetHigh - state.displayHigh) <= 0.005) state.displayHigh = state.targetHigh;
                needMore = true;
            }
        }

        render();
        if (needMore) scheduleFrame();
    }

    function panByMs(deltaMs, smooth = false) {
        if (!state.configured || state.disposed) return;
        state.velocityPxPerMs = 0;
        const base = smooth && state.animatingWheel ? state.targetEndMs : state.viewEndMs;
        const clamped = clampEnd(base + deltaMs);
        if (smooth) {
            state.targetEndMs = clamped;
            state.animatingWheel = true;
            ensureBufferedChunks();
            scheduleFrame();
        } else {
            state.viewEndMs = clamped;
            state.targetEndMs = clamped;
            state.animatingWheel = false;
            ensureBufferedChunks();
            render();
        }
    }

    function onNowClick() {
        panByMs(state.nowMs - state.viewEndMs, true);
    }

    function onPointerDown(e) {
        if (!state.configured || state.disposed) return;
        if (e.pointerType === "mouse" && e.button !== 0) return;
        if (state.dragging) return;

        stopMotion();
        state.dragging = true;
        state.pointerId = e.pointerId;
        state.pointerType = e.pointerType || "mouse";
        state.lastClientX = e.clientX;
        state.lastMoveTime = performance.now();
        state.velocityPxPerMs = 0;

        stageEl.classList.add("is-dragging");
        try {
            stageEl.setPointerCapture(e.pointerId);
        } catch {
        }
    }

    function onPointerMove(e) {
        if (!state.dragging || e.pointerId !== state.pointerId) return;

        const now = performance.now();
        const dx = e.clientX - state.lastClientX;
        const dt = now - state.lastMoveTime;
        state.lastClientX = e.clientX;
        state.lastMoveTime = now;

        if (dx === 0) return;

        if (dt > 0 && dt < 120) {
            const instantV = dx / dt;
            state.velocityPxPerMs = state.velocityPxPerMs * 0.55 + instantV * 0.45;
        } else {
            state.velocityPxPerMs = 0;
        }

        const shiftMs = -(dx / plotWidth()) * state.windowMs;
        state.viewEndMs = clampEnd(state.viewEndMs + shiftMs);
        state.targetEndMs = state.viewEndMs;

        ensureBufferedChunks();
        render();
    }

    function endDrag(e) {
        if (!state.dragging || e.pointerId !== state.pointerId) return;
        state.dragging = false;
        state.pointerId = null;
        stageEl.classList.remove("is-dragging");
        try {
            if (stageEl.hasPointerCapture(e.pointerId)) stageEl.releasePointerCapture(e.pointerId);
        } catch {
        }

        const idleSinceMove = performance.now() - state.lastMoveTime;
        if (state.pointerType === "touch" && idleSinceMove < 80 && Math.abs(state.velocityPxPerMs) > 0.12) {
            scheduleFrame();
        } else {
            state.velocityPxPerMs = 0;
        }
    }

    function onWheel(e) {
        if (!state.configured || state.disposed) return;
        e.preventDefault();

        const useX = Math.abs(e.deltaX) > Math.abs(e.deltaY);
        const raw = useX ? e.deltaX : e.deltaY;
        if (raw === 0) return;

        // Scrolling down (deltaY > 0) or left (deltaX < 0) moves back in time (-1).
        // Scrolling up (deltaY < 0) or right (deltaX > 0) moves forward toward now (+1).
        const direction = useX ? (raw > 0 ? 1 : -1) : (raw > 0 ? -1 : 1);

        const width = plotWidth();
        const absRaw = Math.abs(raw);
        let px;
        if (e.deltaMode === 1) px = absRaw * 40;
        else if (e.deltaMode === 2) px = absRaw * width;
        else px = absRaw;

        const isDiscreteWheel = e.deltaMode !== 0 || px >= 50;
        if (isDiscreteWheel) {
            const minStepMs = state.windowMs * 0.10;
            const proportionalMs = (px / Math.max(width, 300)) * state.windowMs * 0.6;
            panByMs(direction * Math.max(minStepMs, proportionalMs), true);
        } else {
            const fluidMs = (px / Math.max(width, 300)) * state.windowMs;
            panByMs(direction * fluidMs, false);
        }
    }

    function onKeyDown(e) {
        if (!state.configured || state.disposed) return;
        if (e.key === "ArrowLeft") {
            e.preventDefault();
            panByMs(-state.windowMs * 0.15, true);
        } else if (e.key === "ArrowRight") {
            e.preventDefault();
            panByMs(state.windowMs * 0.15, true);
        } else if (e.key === "End") {
            e.preventDefault();
            panByMs(state.nowMs - state.viewEndMs, true);
        }
    }

    nowBtnEl.addEventListener("click", onNowClick);
    stageEl.addEventListener("pointerdown", onPointerDown);
    stageEl.addEventListener("pointermove", onPointerMove);
    stageEl.addEventListener("pointerup", endDrag);
    stageEl.addEventListener("pointercancel", endDrag);
    stageEl.addEventListener("wheel", onWheel, { passive: false });
    stageEl.addEventListener("keydown", onKeyDown);

    return {
        configure(config) {
            if (state.disposed) return;
            stopMotion();
            if (state.rafId) {
                cancelAnimationFrame(state.rafId);
                state.rafId = 0;
            }

            state.configured = true;
            state.metric = config.metric || "";
            state.unit = config.unit || "";
            state.binary = !!config.binary;
            state.hours = Math.max(1, config.hours || 12);
            state.windowMs = state.hours * 3600_000;
            state.nowMs = config.nowMs;
            state.earliestMs = state.nowMs - Math.max(1, config.retentionDays || 180) * 86400_000;
            state.minEndMs = Math.min(state.nowMs, state.earliestMs + state.windowMs);
            state.maxChunkIndex = Math.max(0, Math.ceil((state.nowMs - state.earliestMs) / state.windowMs) - 1);
            const sampleMinutes = Math.max(1, config.sampleMinutes || 5);
            state.gapLimitMs = Math.max(2 * 60_000, Math.min(65 * 60_000, 3 * sampleMinutes * 60_000));

            state.viewEndMs = state.nowMs;
            state.targetEndMs = state.nowMs;
            state.yInitialized = false;
            state.chunks.clear();
            state.inFlight.clear();
            state.failedAt.clear();
            state.mergedSegments = [];

            svg.setAttribute("aria-label", `${state.metric} over time`);

            if (config.initialChunk) {
                state.chunks.set(0, config.initialChunk);
                rebuildSegments();
            }

            render(true);
            ensureBufferedChunks();
        },

        mergeChunk(chunk) {
            if (state.disposed || !state.configured) return;
            state.inFlight.delete(chunk.index);
            if (chunk.ok) {
                state.failedAt.delete(chunk.index);
                state.chunks.set(chunk.index, chunk);
                rebuildSegments();
            } else {
                state.failedAt.set(chunk.index, performance.now());
            }
            render();
        },

        dispose() {
            state.disposed = true;
            if (state.rafId) {
                cancelAnimationFrame(state.rafId);
                state.rafId = 0;
            }
            nowBtnEl.removeEventListener("click", onNowClick);
            stageEl.removeEventListener("pointerdown", onPointerDown);
            stageEl.removeEventListener("pointermove", onPointerMove);
            stageEl.removeEventListener("pointerup", endDrag);
            stageEl.removeEventListener("pointercancel", endDrag);
            stageEl.removeEventListener("wheel", onWheel);
            stageEl.removeEventListener("keydown", onKeyDown);
            hostEl.replaceChildren();
        },
    };
}
