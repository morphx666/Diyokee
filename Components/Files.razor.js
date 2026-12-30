// Dragging a track from the file list onto a deck.
//
// Everything that happens while the mouse moves is decided here: dragover fires dozens of times a
// second, and sending each one to the server to be told "yes, still" is what this replaced. The
// server only hears that a row was picked up, dropped or let go (Files.razor, Player.razor).
//
// The module is evaluated once per page, so the listeners are added once and never removed.

const dragType = "application/x-diyokee-track";
const decks = () => document.querySelectorAll("[data-drop]");

// Asked of the drag itself on every event rather than remembered from its start: a flag that was
// cleared too early left the deck refusing a track that was plainly being dragged over it.
const isTrack = e => e.dataTransfer?.types.includes(dragType) ?? false;

// data-drag on a deck: "ready" while a track is in the air, "over" when it is above that deck.
function mark(over) {
    decks().forEach(deck => {
        const state = deck === over ? "over" : "ready";
        if(deck.dataset.drag !== state) deck.dataset.drag = state;
    });
}

function finish() {
    clearTimeout(starting);
    window.removeEventListener("pointermove", finishIfReleased);
    decks().forEach(deck => delete deck.dataset.drag);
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

const hasFiles = e => e.dataTransfer?.types.includes("Files");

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
        const deck = e.target.closest?.("[data-drop]") ?? null;
        mark(deck);
        if(deck?.dataset.drop === "open") {
            e.preventDefault();             // which is how a page says "you can drop it here"
            e.dataTransfer.dropEffect = "copy";
        }
    } else if(hasFiles(e)) {
        e.preventDefault();
        e.dataTransfer.dropEffect = "none";
    }
}

// Both: a browser may go by either to decide whether the place under the pointer takes a drop.
window.addEventListener("dragenter", over);
window.addEventListener("dragover", over);

window.addEventListener("dragleave", e => {
    if(isTrack(e) && !e.relatedTarget) mark(null);    // out of the window
});

// Capturing, to get here before Blazor does.
window.addEventListener("drop", e => {
    // The browser opens a file dropped on a page, in place of the page: the console would be gone,
    // and the music with it.
    if(isTrack(e) || hasFiles(e)) e.preventDefault();
    if(!isTrack(e)) e.stopImmediatePropagation();
    finish();
}, true);

window.addEventListener("dragend", finish);
