// The deck's scrolling waveform, drawn by the browser.
//
// It used to be drawn by the server: every frame was a few hundred FillRect calls serialised over
// the circuit, sent whenever MonitorPlayback's 30ms timer happened to fire. However fast that got,
// it could never be smooth - frames landed on the server's schedule rather than the display's,
// and the beatmatching strip sampled the playhead on a second, unsynchronised timer, so the same
// position was sometimes shown twice and sometimes skipped.
//
// Now the server sends four things, each only when it changes:
//
//   peaks   once per track, already normalised to 0..1
//   colors  red, green and blue for each peak, or null to draw them all in the deck's colour
//   scene   what to draw on top: beat lines, cues, the loop, the grid editor's furniture
//   motion  where the playhead was, how fast it was moving, and WHEN (server clock)
//
// and this file draws on requestAnimationFrame, extrapolating the playhead from the last motion
// sample. What it draws is still decided in Waveform.razor - this file only places it.

// A correction is bled in over this long instead of being applied as a jump. The rate is exact
// during normal play, so what is left to correct is the position reading's own granularity.
const TAU = 50;

// An error bigger than this much audio is a seek, a jump or a loop, not drift: show it at once.
const SNAP_SECONDS = 0.25;

// A parked deck still reports its position every tick, and the reading wobbles by a fraction of a
// pixel. Following that made a still waveform shimmer. Below this many head units a stopped deck
// stays where it is; a cue, a jump or a nudge moves it much further than this.
const STILL_DEADBAND = 1;

// Device pixels per CSS pixel for the canvas being drawn, for the crisp() helpers below.
let dpr = 1;

const decks = new Map();

// Client clock minus server clock, plus the smallest delivery delay seen. Taking the minimum is
// what removes the circuit's jitter: a sample that arrives late still says exactly when it was
// read. It creeps back up slowly so one freak early arrival cannot pin it forever.
let clockOffset = null;

let frameRequested = false;

export function attach(canvas) {
    if(!canvas || decks.has(canvas)) return;

    const deck = {
        canvas,
        ctx: canvas.getContext("2d"),
        peaks: [],
        colors: null,
        scene: null,
        base: 0,
        rate: 0,        // head units per millisecond
        err: 0,
        t0: 0,
        primed: false,
        dirty: true,
        observer: null,
    };

    // Blazor writes the canvas's width/height attributes on resize, and writing either one wipes
    // it. A paused deck has no animation running to notice, so watch for it.
    deck.observer = new MutationObserver(() => invalidate(deck));
    deck.observer.observe(canvas, { attributes: true, attributeFilter: ["width", "height"] });

    decks.set(canvas, deck);
    invalidate(deck);
}

export function detach(canvas) {
    const deck = decks.get(canvas);
    if(!deck) return;
    deck.observer?.disconnect();
    decks.delete(canvas);
}

export function setPeaks(canvas, peaks) {
    const deck = decks.get(canvas);
    if(!deck) return;
    deck.peaks = peaks ?? [];
    invalidate(deck);
}

export function setColors(canvas, colors) {
    const deck = decks.get(canvas);
    if(!deck) return;
    deck.colors = colors;
    invalidate(deck);
}

export function setScene(canvas, scene) {
    const deck = decks.get(canvas);
    if(!deck) return;
    deck.scene = scene;
    invalidate(deck);
}

// head: playhead in head units (pixels at the current zoom, before the tempo scale)
// ratePerSecond: head units per second; 0 while paused
// serverMs: when the server read it, on its own clock
export function setMotion(canvas, head, ratePerSecond, serverMs) {
    const deck = decks.get(canvas);
    if(!deck) return;

    const now = performance.now();
    const candidate = now - serverMs;
    if(clockOffset === null || candidate < clockOffset) clockOffset = candidate;
    else clockOffset += (candidate - clockOffset) * 0.002;

    const rate = ratePerSecond / 1000;
    const takenAt = serverMs + clockOffset;
    const measured = head + rate * (now - takenAt);

    const hps = deck.scene?.headPerSecond ?? 0;
    const shown = deck.primed ? headAt(deck, now) : measured;
    let err = measured - shown;

    // Inside a loop two positions a loop-length apart are the same place. Without this, a sample
    // that has wrapped a moment before the prediction did would slide the waveform backwards.
    const loop = deck.scene?.loop;
    if(loop && hps > 0) {
        const a = loop.s * hps, b = loop.e * hps, length = b - a;
        if(length > 0 && measured >= a && measured <= b && shown >= a && shown <= b) {
            err -= length * Math.round(err / length);
        }
    }

    if(deck.primed && rate === 0 && deck.rate === 0 && Math.abs(err) < STILL_DEADBAND) return;

    if(!deck.primed || !(hps > 0) || Math.abs(err) > hps * SNAP_SECONDS) {
        deck.base = measured;
        deck.err = 0;
    } else {
        deck.base = shown;
        deck.err = err;
    }

    deck.rate = rate;
    deck.t0 = now;
    deck.primed = true;
    invalidate(deck);
}

function headAt(deck, t) {
    const dt = t - deck.t0;
    let h = deck.base + deck.rate * dt + deck.err * (1 - Math.exp(-dt / TAU));

    // Wrap a running loop here rather than wait for the server to report it, or every pass would
    // overshoot the end by up to a tick and then snap back.
    const loop = deck.scene?.loop;
    const hps = deck.scene?.headPerSecond ?? 0;
    if(loop && deck.rate > 0 && hps > 0) {
        const a = loop.s * hps, b = loop.e * hps;
        if(b > a && deck.base < b && h >= b) h = a + (h - b) % (b - a);
    }

    return h;
}

function invalidate(deck) {
    deck.dirty = true;
    requestFrame();
}

function requestFrame() {
    if(frameRequested) return;
    frameRequested = true;
    requestAnimationFrame(frame);
}

function frame(now) {
    frameRequested = false;
    let animating = false;

    for(const deck of decks.values()) {
        if(!deck.canvas.isConnected) {
            detach(deck.canvas);
            continue;
        }

        const settling = Math.abs(deck.err * Math.exp(-(now - deck.t0) / TAU)) > 0.01;
        const moving = deck.rate !== 0 || settling;

        if(moving || deck.dirty) {
            deck.dirty = false;
            try {
                draw(deck, headAt(deck, now));
            } catch(e) {
                console.error("Waveform draw failed", e);
            }
        }

        if(moving) animating = true;
    }

    if(animating) requestFrame();
}

// Mirrors what Waveform.razor's RenderWaveform used to do, call for call, in the same order.
function draw(deck, head) {
    const sc = deck.scene;
    if(!sc) return;

    const canvas = deck.canvas;
    const ctx = deck.ctx;
    const ratio = sc.ratio > 0 ? sc.ratio : 1;
    if(canvas.width === 0 || canvas.height === 0) return;

    const cw = canvas.width / ratio;
    const ch = canvas.height / ratio;
    const cw2 = cw / 2;
    const ch2 = ch / 2;

    dpr = ratio;
    ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
    ctx.lineWidth = crispWidth(1);
    ctx.setLineDash([]);

    ctx.fillStyle = "#000";
    ctx.fillRect(0, 0, cw, ch);

    ctx.beginPath();
    ctx.strokeStyle = "#ccc";
    ctx.moveTo(0, crisp(ch2));
    ctx.lineTo(cw, crisp(ch2));
    ctx.stroke();

    const peaks = deck.peaks;
    if(peaks.length === 0) return;

    const tempoFactor = sc.tempoFactor > 0 ? sc.tempoFactor : 1;
    const wfw = sc.barWidth / tempoFactor;
    const pbh = head / tempoFactor;
    const ToX = seconds => seconds * sc.secondsToPosX / tempoFactor + cw2 - pbh;

    // The bars, as one path and one fill rather than a call per bar. Left at their exact
    // fractional position, unlike everything thin drawn after them: a wide filled bar scrolls
    // smoothly that way, and snapping it would make the motion step.
    //
    // With colours of their own they cannot share a fill, so then it is a call per bar.
    const colors = deck.colors;
    if(wfw > 0) {
        ctx.beginPath();
        for(let i = Math.max(0, Math.floor((pbh - cw2) / wfw - 1)); i < peaks.length; i++) {
            const x = i * wfw + cw2 - pbh;
            if(x >= cw) break;
            const y = ch2 - peaks[i] * ch2;
            const c = i * 3;
            if(colors && c + 2 < colors.length) {
                ctx.fillStyle = `rgb(${colors[c]},${colors[c + 1]},${colors[c + 2]})`;
                ctx.fillRect(x, y, wfw - 1, ch - y * 2);
            } else {
                ctx.rect(x, y, wfw - 1, ch - y * 2);
            }
        }
        ctx.fillStyle = sc.color;
        ctx.fill();
    }

    // Beat lines, then bar lines. Which beat goes in which list is decided by the server.
    strokeVerticals(ctx, sc.beats, sc.gridEditing ? "#b4b4b4" : "#888", ToX, cw, ch);
    strokeVerticals(ctx, sc.bars, "#2ef", ToX, cw, ch);

    if(sc.gridDetail) {
        drawRuler(ctx, cw);
        drawAnchors(ctx, sc.anchors, ToX, cw, ch);
    }
    if(sc.gridEditing) drawGridEditing(ctx, sc, ToX, cw, ch);

    if(sc.loop) {
        const x1 = edge(ToX(sc.loop.s));
        const x2 = edge(ToX(sc.loop.e));
        ctx.fillStyle = sc.loopColor;
        ctx.fillRect(x1, 0, x2 - x1, ch);
    }

    if(sc.cues?.length) {
        const p = 2;
        const heightHack = 12;
        ctx.font = "10px sans-serif";
        ctx.strokeStyle = "#f92";
        for(const cue of sc.cues) {
            // The +0.5 the server version carried was this same fix done by hand, right only
            // while the playhead sat on a whole pixel - which it no longer does.
            const at = ToX(cue.p);
            const width = ctx.measureText(cue.n).width;
            if(at < -width || at >= cw) continue;

            const lx = edge(at);
            const x = crisp(at);

            ctx.beginPath();
            ctx.fillStyle = "#f92";
            ctx.fillRect(lx, p, width + 4 * p, heightHack + p);
            ctx.fillStyle = "#000";
            ctx.fillText(cue.n, lx + p, 10 + p);

            ctx.moveTo(x, 0);
            ctx.lineTo(x, ch);
            ctx.stroke();
        }
    }
}

// Thin things are placed on whole device pixels. The playhead is fractional now, and a 1px line
// at a fractional x is smeared across two pixel columns at partial brightness - a brightness
// that changes every frame as it moves, which reads as flicker. Snapped, a line steps a pixel at
// a time but stays sharp and steady, and at most half a pixel from the bars it marks.
//
// crisp: the centre for a stroke `width` CSS px wide. Odd device widths centre on a half pixel.
function crisp(x, width = 1) {
    const d = Math.max(1, Math.round(width * dpr));
    const offset = d % 2 ? 0.5 : 0;
    return (Math.round(x * dpr - offset) + offset) / dpr;
}

// A stroke width that covers whole device pixels, so crisp() has something to line up.
function crispWidth(width = 1) {
    return Math.max(1, Math.round(width * dpr)) / dpr;
}

// The edge of a filled area or the start of text, on a pixel boundary.
function edge(x) {
    return Math.round(x * dpr) / dpr;
}

function strokeVerticals(ctx, list, style, ToX, cw, ch) {
    if(!list?.length) return;
    ctx.beginPath();
    ctx.strokeStyle = style;
    for(const seconds of list) {
        const x = crisp(ToX(seconds));
        if(x < 0 || x >= cw) continue;
        ctx.moveTo(x, 0);
        ctx.lineTo(x, ch);
    }
    ctx.stroke();
}

// The beat-handle CSS in Waveform.razor.scss lines up with RULER_HEIGHT. The canvas is drawn in
// CSS pixels (the transform applies the device ratio), so the two match without conversion.
const RULER_HEIGHT = 11;
const FLAG_HALF_WIDTH = 4;
const FADE_STEPS = 6;

function rgba(t, alpha) {
    return `rgba(${t[0]},${t[1]},${t[2]},${+alpha.toFixed(3)})`;
}

// A lane for the grid's own furniture. Drawn over the beat lines on purpose: it clips them at the
// top, which is what separates "the grid" from "the audio" instead of letting every line run the
// whole way up through the flags. Everything grid-related that is not a line through the audio
// belongs up here, so the waveform itself stays clear.
function drawRuler(ctx, cw) {
    ctx.fillStyle = "rgba(14,14,14,0.72)";
    ctx.fillRect(0, 0, cw, RULER_HEIGHT);

    ctx.beginPath();
    ctx.strokeStyle = "rgba(255,255,255,0.10)";
    ctx.moveTo(0, RULER_HEIGHT + 0.5);
    ctx.lineTo(cw, RULER_HEIGHT + 0.5);
    ctx.stroke();
}

// The custom markers themselves. Two kinds, and telling them apart is the point:
//
//   a REFERENCE carries the tempo of the segment before it, so it changes nothing - it is there
//   to hold a stretch of already-correct grid still while something later is fixed. Drawn as a
//   hollow marker in neutral grey.
//
//   an ADJUSTED marker starts a segment at a different tempo, which is what a drag produces.
//   Drawn filled and tinted: amber where the track runs slow and playback is pushed, blue where it
//   runs fast and is held back. The tint is worked out by Waveform.razor's AnchorTint.
function drawAnchors(ctx, anchors, ToX, cw, ch) {
    if(!anchors?.length) return;

    for(const anchor of anchors) {
        const x = crisp(ToX(anchor.p));
        if(x < -10 || x > cw + 10) continue;

        const tint = anchor.t;

        // The line, fading out downward instead of a hard bar the full height of the canvas. An
        // anchor needs to be findable, not to compete with the waveform for the eye.
        for(let step = 0; step < FADE_STEPS; step++) {
            const y0 = RULER_HEIGHT + (ch - RULER_HEIGHT) * step / FADE_STEPS;
            const y1 = RULER_HEIGHT + (ch - RULER_HEIGHT) * (step + 1) / FADE_STEPS;
            const alpha = 0.5 * (1.0 - step / FADE_STEPS);

            ctx.beginPath();
            ctx.strokeStyle = rgba(tint, alpha);
            ctx.moveTo(x, y0);
            ctx.lineTo(x, y1);
            ctx.stroke();
        }

        // The flag, in the ruler strip. Hollow for a reference, solid for an adjustment - readable
        // without relying on colour alone, since the tint is grey for both a reference and an
        // on-tempo anchor.
        ctx.beginPath();
        ctx.moveTo(x - FLAG_HALF_WIDTH, 1);
        ctx.lineTo(x + FLAG_HALF_WIDTH, 1);
        ctx.lineTo(x + FLAG_HALF_WIDTH, RULER_HEIGHT - 3);
        ctx.lineTo(x, RULER_HEIGHT);
        ctx.lineTo(x - FLAG_HALF_WIDTH, RULER_HEIGHT - 3);
        ctx.closePath();

        if(anchor.r) {
            ctx.fillStyle = rgba(tint, 0.15);
            ctx.fill();
            ctx.strokeStyle = rgba(tint, 0.95);
            ctx.stroke();
        } else {
            ctx.fillStyle = rgba(tint, 0.95);
            ctx.fill();
        }
    }
}

// The editing overlay: what only makes sense while a drag is possible.
function drawGridEditing(ctx, sc, ToX, cw, ch) {
    // Where the beats were when this drag started. Every other reference on screen travels with
    // the grid, so without these it is oddly hard to see how far it has actually moved.
    if(sc.ghosts?.length) {
        ctx.setLineDash([2, 3]);
        ctx.beginPath();
        ctx.strokeStyle = "#ff6b3d55";
        for(const seconds of sc.ghosts) {
            const x = crisp(ToX(seconds));
            if(x < 0 || x >= cw) continue;
            ctx.moveTo(x, 0);
            ctx.lineTo(x, ch);
        }
        ctx.stroke();
        ctx.setLineDash([]);
    }

    // The beat under the hand, plus the tempo the drag is producing.
    const drag = sc.drag;
    if(drag) {
        const x = crisp(ToX(drag.s), 2);

        ctx.beginPath();
        ctx.strokeStyle = "#fff";
        ctx.lineWidth = crispWidth(2);
        ctx.moveTo(x, 0);
        ctx.lineTo(x, ch);
        ctx.stroke();
        ctx.lineWidth = crispWidth(1);

        ctx.font = "11px sans-serif";
        const width = ctx.measureText(drag.label).width;
        const lx = edge(Math.min(Math.max(x + 6, 0), cw - width - 8));
        ctx.fillStyle = "#000000cc";
        ctx.fillRect(lx, 4, width + 8, 16);
        ctx.fillStyle = rgba(drag.t, 1);
        ctx.fillText(drag.label, lx + 4, 16);
    }
}
