// Reads a MIDI controller plugged into the computer this page is on, and sends what it says to Diyokee
// (Classes/ClientMidi.cs). Started by MainConsole on every page of another computer, so that the
// controller works without the settings being open.
//
// Which controller, and its profile, are remembered by the browser: they are about this computer.

const key = "diyokee-midi";
const replaced = 4001;          // see ClientMidi.Replaced

let access = null, port = null, socket = null, retry = 0;
let leading = false, started = false, watcher = null, problem = "";

function remembered() {
    try {
        return { enabled: false, name: "", profile: "", ...JSON.parse(localStorage.getItem(key)) };
    } catch {
        return { enabled: false, name: "", profile: "" };
    }
}

const supported = () => "requestMIDIAccess" in navigator;
const inputs = () => access ? [...access.inputs.values()].filter(i => i.state === "connected") : [];

async function allowed() {
    try {
        return (await navigator.permissions.query({ name: "midi" })).state === "granted";
    } catch {
        return false;
    }
}

export function start() {
    if(started || !supported()) return;
    started = true;

    // With several tabs open one of them does it, or everything would be sent twice. The browser gives
    // the lock to the next one when that tab closes.
    navigator.locks.request(key, () => {
        leading = true;
        update();
        return new Promise(() => { });
    });
    window.addEventListener("storage", e => { if(e.key === key) update(); });
}

// Makes everything as it is remembered. One at a time, as parts of it wait.
let updating = Promise.resolve();
function update() {
    updating = updating.then(apply).catch(error => console.error(error));
    return updating;
}

async function apply() {
    clearTimeout(retry);
    const wanted = remembered();

    // Asking brings up the browser's question, which is for turnOn to do, when somebody has clicked.
    if(wanted.enabled && !access && await allowed()) await getAccess();

    const found = leading && wanted.enabled ? inputs().find(i => i.name === wanted.name) ?? null : null;
    if(found !== port) {
        if(port) {
            port.onmidimessage = null;
            port.close();
        }
        port = found;
        if(port) port.onmidimessage = send;
    }

    if(!port) {
        // Closing it is also what lets go of anything held on a controller that was unplugged.
        const old = socket;
        socket = null;
        old?.close();
    } else if(socket?.readyState === WebSocket.OPEN) {
        introduce();
    } else if(socket?.readyState !== WebSocket.CONNECTING) {
        connect();
    }
    tell();
}

async function getAccess() {
    access = await navigator.requestMIDIAccess();
    access.onstatechange = update;
}

function connect() {
    const mine = socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/midi`);
    mine.onopen = () => { if(mine === socket) introduce(); };
    mine.onclose = e => {
        if(mine !== socket) return;
        socket = null;
        if(e.code !== replaced) retry = setTimeout(update, 2000);
    };
}

function introduce() {
    const { name, profile } = remembered();
    socket.send(JSON.stringify({ name, profile }));
}

// Nothing is kept for later while there is no connection: a control moved then is old news.
function send(e) {
    const data = e.data;
    if(data.length < 2 || data.length > 3 || data[0] < 0x80 || data[0] >= 0xF0) return;
    if(socket?.readyState === WebSocket.OPEN) socket.send(data);
}

// ---- for the settings

export function watch(component) {
    watcher = component;
    return state();
}

export function unwatch() {
    watcher = null;
}

function tell() {
    watcher?.invokeMethodAsync("ShowState", state()).catch(() => { });
}

function state() {
    return { supported: supported(), secure: isSecureContext, problem, asked: access !== null, inputs: [...new Set(inputs().map(i => i.name))], ...remembered() };
}

export async function turnOn() {
    problem = "";
    try {
        if(!access) await getAccess();
    } catch(error) {
        problem = error.message;
        tell();
        return;
    }
    const was = remembered();
    await choose(true, was.name, was.profile);
}

export async function choose(enabled, name, profile) {
    localStorage.setItem(key, JSON.stringify({ enabled, name, profile }));
    await update();
}
