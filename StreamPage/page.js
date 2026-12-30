// The player and what is playing. Asks /_page/now once a second and shows the decks it lists: none,
// one, or two during a mix. Served by Classes/StreamServer.cs.
(() => {
    "use strict";

    const $ = id => document.getElementById(id);
    const body = document.body;
    const audio = $("audio");
    const mount = "/" + body.dataset.mount;

    const POLL_MS = 1000;
    const HISTORY_MS = 60000;
    const LINGER_MS = 2500;     // a deck cut out with the fader for a moment is not a track ending
    const STALL_MS = 8000;

    // ---------------------------------------------------------------- the stream

    // stopped | connecting | playing. "connecting" also covers reconnecting: once the listener has
    // pressed play the page keeps trying until they press stop.
    let state = "stopped";
    let connectedAt = 0;
    let burst = 0;              // seconds of recent audio the server opens a connection with
    let retry = 0;
    let lastTime = 0, lastMoved = 0;

    const PLAY_TEXT = { stopped: "Listen live", connecting: "Connecting", playing: "Stop" };

    function setState(next) {
        state = next;
        body.dataset.state = next;
        $("play-text").textContent = PLAY_TEXT[next];
        if("mediaSession" in navigator) navigator.mediaSession.playbackState = next === "stopped" ? "none" : "playing";
    }

    function connect() {
        clearTimeout(retry);
        setState("connecting");
        lastTime = 0;
        lastMoved = connectedAt = performance.now();

        // A fresh address each time, or a browser may resume what it had buffered - the past.
        audio.src = `${mount}?t=${Date.now()}`;
        audio.play().catch(e => {
            // Not allowed to play without another click. Anything else also raises "error".
            if(e.name === "NotAllowedError") stop();
        });
    }

    function reconnect(delay = 2000) {
        if(state === "stopped") return;
        setState("connecting");
        clearTimeout(retry);
        retry = setTimeout(connect, delay);
    }

    function stop() {
        clearTimeout(retry);
        setState("stopped");
        audio.pause();
        audio.removeAttribute("src");
        audio.load();           // drops the connection, which pausing does not
    }

    audio.addEventListener("loadstart", () => { if(state !== "stopped") connectedAt = performance.now(); });
    audio.addEventListener("playing", () => { if(state !== "stopped") setState("playing"); });
    audio.addEventListener("error", () => { if(audio.hasAttribute("src")) reconnect(); });
    // The server closed it, which a change of stream settings does; it is back in a moment.
    audio.addEventListener("ended", () => reconnect(300));
    // Paused from outside the page - headphones unplugged, a call - means stop: a live stream has
    // no place to pick up from.
    audio.addEventListener("pause", () => { if(state === "playing" && !audio.ended && !audio.error) stop(); });

    $("play").addEventListener("click", () => state === "stopped" ? connect() : stop());

    if("mediaSession" in navigator) {
        navigator.mediaSession.setActionHandler("play", connect);
        navigator.mediaSession.setActionHandler("pause", stop);
        navigator.mediaSession.setActionHandler("stop", stop);
    }

    function watchForStall() {
        if(state === "stopped") return;
        const now = performance.now();
        if(audio.currentTime !== lastTime) {
            lastTime = audio.currentTime;
            lastMoved = now;
        } else if(now - lastMoved > STALL_MS) {
            lastMoved = now;
            reconnect();
        }
    }

    // How far behind the decks the listener is, in ms. The server sends the last `burst` seconds on
    // connecting and live audio from then on, so what has been heard says how old it is.
    function lag() {
        if(state !== "playing") return 0;
        const ms = performance.now() - connectedAt + (burst - audio.currentTime) * 1000;
        return Math.min(Math.max(ms, 0), HISTORY_MS / 2);
    }

    // ---------------------------------------------------------------- volume

    const volume = $("volume");
    try { volume.value = localStorage.getItem("diyokee-volume") ?? 1; } catch { }
    const applyVolume = () => { audio.volume = Number(volume.value); };
    volume.addEventListener("input", () => {
        applyVolume();
        try { localStorage.setItem("diyokee-volume", volume.value); } catch { }
    });
    applyVolume();

    $("direct").textContent = $("direct").href;

    // ---------------------------------------------------------------- what is playing

    // Every answer, with when it was true. While listening, the page shows the one that matches
    // the audio being heard rather than the newest, or a title would change before the track does.
    let history = [];
    let failures = 0;
    const waves = new Map();    // deck id -> heights, or a pending marker

    async function poll() {
        const asked = performance.now();
        try {
            const response = await fetch("/_page/now", { cache: "no-store", signal: AbortSignal.timeout(5000) });
            if(!response.ok) throw new Error(response.status);
            const now = await response.json();
            const at = (asked + performance.now()) / 2;
            burst = now.burst;
            failures = 0;
            history.push({ at, decks: now.decks });
            history = history.filter(h => at - h.at < HISTORY_MS);
            now.decks.forEach(fetchWave);
        } catch {
            failures++;
        }
        watchForStall();
        show();
        setTimeout(poll, POLL_MS);
    }

    async function fetchWave(deck) {
        if(!deck.hasWave || waves.has(deck.id)) return;
        waves.set(deck.id, null);
        try {
            const response = await fetch(`/_page/wave?id=${encodeURIComponent(deck.id)}`);
            if(!response.ok) throw new Error(response.status);
            waves.set(deck.id, await response.json());
            while(waves.size > 20) waves.delete(waves.keys().next().value);
            cards.get(deck.id)?.draw();
        } catch {
            waves.delete(deck.id);
        }
    }

    // ---------------------------------------------------------------- decks on the page

    const cards = new Map();    // deck id -> card
    const holder = $("decks");

    function time(seconds) {
        const s = Math.max(0, Math.floor(seconds));
        const two = n => String(n).padStart(2, "0");
        return s >= 3600 ? `${Math.floor(s / 3600)}:${two(Math.floor(s / 60) % 60)}:${two(s % 60)}` : `${Math.floor(s / 60)}:${two(s % 60)}`;
    }

    function setText(element, text) {
        if(element.textContent !== text) element.textContent = text;
        element.hidden = text === "";
    }

    function createCard(id) {
        const root = $("deck").content.firstElementChild.cloneNode(true);
        const q = selector => root.querySelector(selector);
        const wave = q(".wave"), canvases = [q(".ahead"), q(".played")];
        const card = { id, root, deck: null, at: 0, seenAt: 0, leaving: 0 };

        card.draw = () => {
            const heights = waves.get(id);
            const width = wave.clientWidth, height = wave.clientHeight, ratio = window.devicePixelRatio || 1;
            if(!width || !height) return;
            for(const canvas of canvases) {
                canvas.width = Math.round(width * ratio);
                canvas.height = Math.round(height * ratio);
                const gc = canvas.getContext("2d");
                gc.scale(ratio, ratio);
                gc.fillStyle = card.deck.color;
                const step = 4, bars = Math.floor(width / step);
                for(let i = 0; i < bars; i++) {
                    let peak = 0;
                    if(heights) {
                        const from = Math.floor(i * heights.length / bars);
                        const to = Math.max(from + 1, Math.floor((i + 1) * heights.length / bars));
                        for(let j = from; j < to; j++) peak = Math.max(peak, heights[j]);
                    }
                    const h = Math.max(2, peak / 100 * height);
                    gc.fillRect(i * step, (height - h) / 2, step - 1, h);
                }
            }
        };

        card.update = (deck, at) => {
            const recolor = card.deck?.color !== deck.color;
            card.deck = deck;
            card.at = at;
            setText(q(".title"), deck.title || "Untitled");
            setText(q(".artist"), deck.artist);
            setText(q(".album"), [deck.album, deck.year].filter(Boolean).join(", "));
            setText(q(".bpm dd"), deck.bpm > 0 ? deck.bpm.toFixed(1) : "");
            q(".bpm").hidden = !(deck.bpm > 0);
            setText(q(".key dd"), deck.key);
            q(".key").hidden = !deck.key;
            setText(q(".length"), deck.duration > 0 ? time(deck.duration) : "");
            if(recolor) card.draw();
        };

        // Between answers the position is carried on at the speed the deck was going.
        card.move = heardAt => {
            const { position, rate, duration } = card.deck;
            const seconds = Math.min(Math.max(position + (heardAt - card.at) / 1000 * rate, 0), duration || Infinity);
            setText(q(".elapsed"), time(seconds));
            root.style.setProperty("--at", `${duration > 0 ? (seconds / duration * 100).toFixed(3) : 0}%`);
        };

        new ResizeObserver(() => { if(card.deck) card.draw(); }).observe(wave);
        return card;
    }

    const blend = document.createElement("div");
    blend.className = "blend";
    blend.innerHTML = '<span>In the mix</span><span class="blend-bar" aria-hidden="true"><i></i><i></i></span>';

    let announced = "";

    function show() {
        const now = performance.now();
        const heardAt = now - lag();
        const offAir = failures >= 3;

        let entry = history[0];
        for(const h of history) if(h.at <= heardAt) entry = h;
        const decks = offAir || !entry ? [] : entry.decks;

        for(const deck of decks) {
            let card = cards.get(deck.id);
            if(!card) {
                card = createCard(deck.id);
                cards.set(deck.id, card);
                card.root.classList.add("closed");
                // Ids start with the deck's number, so A stays above B whichever came first.
                const next = [...cards.values()].filter(c => c !== card && c.id > deck.id).sort((a, b) => a.id < b.id ? -1 : 1)[0];
                holder.insertBefore(card.root, next?.root ?? null);
                card.update(deck, entry.at);
                card.root.offsetHeight;     // so it opens from closed, instead of starting open
            } else {
                card.update(deck, entry.at);
            }
            clearTimeout(card.leaving);
            card.leaving = 0;
            card.seenAt = now;
            card.root.classList.remove("closed");
        }

        for(const card of cards.values()) {
            if(card.leaving || decks.some(d => d.id === card.id)) continue;
            // Replaced on its own deck, there is nothing to wait for.
            const replaced = decks.some(d => d.id.split("-")[0] === card.id.split("-")[0]);
            if(!replaced && !offAir && now - card.seenAt < LINGER_MS) continue;
            card.root.classList.add("closed");
            card.leaving = setTimeout(() => {
                card.root.remove();
                cards.delete(card.id);
            }, 650);
        }

        const shown = [...cards.values()].filter(c => !c.leaving).sort((a, b) => a.id < b.id ? -1 : 1);
        const mixing = shown.length > 1;
        const loudest = Math.max(...shown.map(c => c.deck.level));
        for(const card of shown) card.root.style.setProperty("--level", (card.deck.level / loudest).toFixed(3));
        holder.classList.toggle("mixing", mixing);
        if(mixing) {
            if(blend.previousElementSibling !== shown[0].root) shown[0].root.after(blend);
            blend.querySelectorAll("i").forEach((bar, i) => {
                const heard = decks.some(d => d.id === shown[i].id);
                bar.style.flexGrow = heard ? shown[i].deck.level : 0;
                bar.style.backgroundColor = shown[i].deck.color;
            });
        } else {
            blend.remove();
        }

        const empty = $("empty");
        empty.hidden = cards.size > 0 || (!entry && !offAir);
        setText(empty, empty.hidden ? empty.textContent : offAir ? "The stream is off air. This page will pick it up when it returns." : "Nothing is playing right now.");
        empty.hidden = cards.size > 0 || (!entry && !offAir);

        $("air").classList.toggle("on", !offAir && !!entry);
        $("air-text").textContent = offAir ? "Off air" : entry ? "On air" : "Connecting";

        describe(shown.map(c => c.deck));
    }

    // The same thing in words: the tab, the phone's lock screen, and screen readers.
    function describe(decks) {
        const names = decks.map(d => [d.artist, d.title || "Untitled"].filter(Boolean).join(" - "));
        const text = names.join(" + ");
        if(text === announced) return;
        announced = text;

        document.title = text ? `${text} | Diyokee live` : "Diyokee live";
        $("announce").textContent = text ? `Now playing: ${names.join(", mixed with ")}` : "";
        if("mediaSession" in navigator && "MediaMetadata" in window) {
            navigator.mediaSession.metadata = new MediaMetadata({
                title: decks.map(d => d.title || "Untitled").join(" + ") || "Live",
                artist: decks.map(d => d.artist).filter(Boolean).join(" + "),
                album: "Diyokee live",
                artwork: [{ src: "/_page/icon.png", type: "image/png" }]
            });
        }
    }

    function frame() {
        const heardAt = performance.now() - lag();
        for(const card of cards.values()) if(card.deck) card.move(heardAt);
        requestAnimationFrame(frame);
    }

    poll();
    frame();
})();
