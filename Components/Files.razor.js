// Dragging a track from the file list onto a deck, and audio files from the computer onto a deck, a
// folder or the list.
//
// Everything that happens while the mouse moves is decided here: dragover fires dozens of times a
// second, and sending each one to the server to be told "yes, still" is what this replaced. The
// server only hears that a row was picked up, dropped or let go (Files.razor, Player.razor).
//
// The module is evaluated once per page, so the listeners are added once and never removed.

const dragType = "application/x-diyokee-track";
const decks = () => [...document.querySelectorAll("[data-drop]:not([data-import])")];     // in the mixer's order
const places = () => [...document.querySelectorAll("[data-drop]")];
const list = () => document.querySelector(".files-container");

// Asked of the drag itself on every event rather than remembered from its start: a flag that was
// cleared too early left the deck refusing a track that was plainly being dragged over it.
const isTrack = e => e.dataTransfer?.types.includes(dragType) ?? false;

// data-drag on a place: "ready" while something it takes is in the air, "over" when it is above it.
function mark(over, all = decks()) {
    all.forEach(place => {
        const state = place === over ? "over" : "ready";
        if(place.dataset.drag !== state) place.dataset.drag = state;
    });
}

function finish() {
    clearTimeout(starting);
    window.removeEventListener("pointermove", finishIfReleased);
    places().forEach(place => delete place.dataset.drag);
}

// dragend goes to the row, so it never comes if the list was filled again meanwhile. The pointer
// moving with no button down also means that it is over. With the button still down it means
// nothing: the browser goes on sending moves for a moment after a drag has begun.
let starting = 0;
function finishIfReleased(e) {
    if(e.buttons === 0) finish();
}

// What follows the pointer: the track, rather than whichever cell was grabbed.
function setDragImage(e, row) {
    const [artist, title] = [...row.querySelectorAll(".cell")].map(cell => cell.innerText.trim());
    const label = document.createElement("div");
    label.className = "track-drag-image";
    label.textContent = [artist, title].filter(text => text).join(" - ") || "Track";
    document.body.append(label);
    e.dataTransfer.setDragImage(label, -12, -12);
    setTimeout(() => label.remove());       // the browser has taken its picture by then
}

const hasFiles = e => e.dataTransfer?.types.includes("Files") ?? false;
const placeUnder = e => e.target.closest?.("[data-drop]") ?? null;
const takes = place => place?.dataset.drop === "open";

window.addEventListener("dragstart", e => {
    const row = e.target.closest?.(".file-row");
    if(!row) return;

    e.dataTransfer.setData(dragType, "track");
    e.dataTransfer.effectAllowed = "copy";
    setDragImage(e, row);
    // Not yet: Chrome may cancel a drag whose page changes inside dragstart.
    starting = setTimeout(() => mark(null));
    window.addEventListener("pointermove", finishIfReleased);
});

function over(e) {
    if(isTrack(e)) {
        const deck = e.target.closest?.("[data-drop]:not([data-import])") ?? null;
        mark(deck);
        if(deck?.dataset.drop === "open") {
            e.preventDefault();             // which is how a page says "you can drop it here"
            e.dataTransfer.dropEffect = "copy";
        }
    } else if(hasFiles(e)) {
        // Always, even where it cannot go: what the page does not claim, the browser opens.
        e.preventDefault();
        const place = placeUnder(e);
        // The list says why for a folder that takes none, whose row has no room to.
        mark(place?.dataset.drop === "denied" ? list() : place, places());
        e.dataTransfer.dropEffect = takes(place) ? "copy" : "none";
        // A drag from outside has no dragend. This is how one that was let go elsewhere is noticed.
        window.addEventListener("pointermove", finishIfReleased);
    }
}

// Both: a browser may go by either to decide whether the place under the pointer takes a drop.
window.addEventListener("dragenter", over);
window.addEventListener("dragover", over);

window.addEventListener("dragleave", e => {
    if(e.relatedTarget) return;             // still in the window
    if(isTrack(e)) mark(null); else finish();
});

// Capturing, to get here before Blazor does.
window.addEventListener("drop", e => {
    // The browser opens a file dropped on a page, in place of the page: the console would be gone,
    // and the music with it.
    if(isTrack(e) || hasFiles(e)) e.preventDefault();
    if(!isTrack(e)) e.stopImmediatePropagation();
    finish();

    if(!isTrack(e) && hasFiles(e)) {
        const place = placeUnder(e);
        // Read now: the browser empties dataTransfer as soon as this returns.
        if(takes(place)) importFiles(place, [...e.dataTransfer.files]);
    }
}, true);

window.addEventListener("dragend", finish);

// ---------------------------------------------------------------- files from the computer

// They are sent to the computer Diyokee runs on, where the sound is made: Classes/ImportedTracks.cs.
// The .NET half is in Files.razor.

let net, extensions = [], route, header;
export function connect(reference, supported, address, headerName) {
    [net, extensions, route, header] = [reference, supported, address, headerName];
}

const canPlay = file => extensions.some(extension => file.name.toLowerCase().endsWith(extension));

// What is written over a place while files arrive there. Only the last to write there may clear it.
const notices = new WeakMap();
function notice(place, text, { progress = 0, error = false, clearAfter = 0 } = {}) {
    clearTimeout(notices.get(place));
    place.dataset.notice = text;
    place.style.setProperty("--notice-progress", `${progress * 100}%`);
    place.toggleAttribute("data-notice-error", error);
    if(clearAfter) notices.set(place, setTimeout(() => clearNotice(place), clearAfter));
}

function clearNotice(place) {
    clearTimeout(notices.get(place));
    delete place.dataset.notice;
    place.removeAttribute("data-notice-error");
}

// Not fetch, which does not say how much has gone.
function send(file, provider, folder, onProgress) {
    return new Promise((resolve, reject) => {
        const request = new XMLHttpRequest();
        request.open("POST", `${route}?${new URLSearchParams({ name: file.name, provider, folder })}`);
        request.setRequestHeader(header, "1");
        request.upload.onprogress = e => onProgress(e.loaded / file.size);
        request.onload = () => request.status === 200
            ? resolve(JSON.parse(request.responseText).path)
            : reject(new Error(request.responseText || "The file was refused"));
        request.onerror = () => reject(new Error("The file could not be sent"));
        request.send(file);
    });
}

const count = tracks => tracks === 1 ? "1 track" : `${tracks} tracks`;

// On a deck the first is loaded and the rest only copied. On a folder all are only copied, into it; the
// list stands for the folder it shows. With no provider they go to the folder for imported tracks.
async function importFiles(place, files) {
    const slot = decks().indexOf(place);        // -1 for a folder or the list
    const { import: folder = "", importProvider: provider = "" } = place.dataset;
    const where = place === list() ? place.dataset.dropLabel.replace("Copy to ", "") : place.dataset.importName;
    if(slot < 0) place = list();                // a folder's row has no room to say anything

    const tracks = files.filter(canPlay);
    const skipped = files.length - tracks.length;
    if(tracks.length === 0) {
        notice(place, `Diyokee plays ${extensions.map(e => e.slice(1)).join(", ")}`, { error: true, clearAfter: 4000 });
        return;
    }

    let copied = 0, problem = null;
    try {
        const reservation = slot < 0 ? 0 : await net.invokeMethodAsync("ReserveDeck", slot);
        if(slot >= 0 && !reservation) throw new Error("Locked while playing");

        for(const [i, file] of tracks.entries()) {
            const which = tracks.length > 1 ? `${i + 1} of ${tracks.length}: ` : "";
            const show = progress => notice(place, `${which}Copying ${Math.floor(progress * 100)}%`, { progress });

            let path = await net.invokeMethodAsync("FindTrack", file.name, file.size, provider, folder);
            if(!path) {
                show(0);
                try {
                    path = await send(file, provider, folder, show);
                } catch(error) {                // the others may still make it
                    problem = tracks.length > 1 ? `${file.name}: ${error.message}` : error.message;
                    continue;
                }
                copied++;
            }
            if(i === 0 && slot >= 0) {
                notice(place, "Loading", { progress: 1 });
                problem = await net.invokeMethodAsync("LoadImported", reservation, path);
            }
        }
    } catch(error) {
        problem = error.message;
    }

    try {
        await net.invokeMethodAsync("ImportFinished", copied, provider, folder);
    } catch {                                   // the page has lost its server, and will reload
    }

    if(problem) {
        notice(place, problem, { error: true, clearAfter: 5000 });
    } else if(skipped) {
        notice(place, `${count(skipped)} skipped: not a kind Diyokee plays`, { error: true, clearAfter: 5000 });
    } else if(slot < 0) {
        notice(place, copied ? `${count(copied)} copied to ${where}` : `Already in ${where}`, { clearAfter: 2500 });
    } else if(tracks.length > 1) {
        notice(place, `${count(tracks.length - 1)} more ready in the library`, { clearAfter: 2500 });
    } else {
        clearNotice(place);
    }
}
