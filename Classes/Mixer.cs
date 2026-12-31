using static Diyokee.Settings;

namespace Diyokee;

// The two decks and what sits between them: the crossfader, the gain and the headphone knobs. There
// is one, made when the application starts, and it plays on whether or not a page is open.
//
// A page (Components/Pages/MainConsole.razor) draws it and calls its methods, as it does with a
// Deck, and opening one must change nothing here: a page that pushed its own defaults would reset
// a live fader on every reload. The controller's half is in Mixer.Midi.cs.
public sealed partial class Mixer {
    public Deck DeckA { get; }
    public Deck DeckB { get; }
    public IReadOnlyList<Deck> Decks { get; }

    // Where each control stands, 0 to 1. The crossfader runs backwards: 1 is all deck A.
    public double Crossfader { get; private set; } = 0.5;
    public double Gain { get; private set; } = 0.5;
    public double MonitorVolume { get; private set; } = 0.5;
    public double MonitorMix { get; private set; } = 0.5;

    // One of the four has moved. Raised on whatever thread moved it.
    public event Action? Changed;

    public Mixer() {
        PlayerSettings[] slots = Program.Settings.Playback.Players;
        DeckA = new(slots[0]);
        DeckB = new(slots[1]);
        DeckA.Other = DeckB;
        DeckB.Other = DeckA;
        Decks = [DeckA, DeckB];
        loaders = [new(), new()];

        ApplyCrossfader();
        ApplyGain();
        ApplyMonitor();
    }

    // ---------------------------------------------------------------- controls

    public void SetCrossfader(double value) {
        value = Math.Clamp(value, 0, 1);
        if(Crossfader == value) return;
        Crossfader = value;
        ApplyCrossfader();
        Deck.Raise(Changed);
    }

    public void SetGain(double value) {
        value = Math.Clamp(value, 0, 1);
        if(Gain == value) return;
        Gain = value;
        ApplyGain();
        Deck.Raise(Changed);
    }

    public void SetMonitorVolume(double value) {
        value = Math.Clamp(value, 0, 1);
        if(MonitorVolume == value) return;
        MonitorVolume = value;
        ApplyMonitor();
        Deck.Raise(Changed);
    }

    public void SetMonitorMix(double value) {
        value = Math.Clamp(value, 0, 1);
        if(MonitorMix == value) return;
        MonitorMix = value;
        ApplyMonitor();
        Deck.Raise(Changed);
    }

    // Each deck is at full volume until the crossfader passes the middle on its way to the other.
    private void ApplyCrossfader() {
        double value = Crossfader;
        DeckA.SetCrossFaderVolume(value >= 0.5 ? 1 : 2 * value);
        DeckB.SetCrossFaderVolume(value <= 0.5 ? 1 : 2 * (1 - value));
    }

    private void ApplyGain() {
        foreach(Deck deck in Decks) deck.SetGain((float)(Gain * 2));
    }

    private void ApplyMonitor() {
        foreach(Deck deck in Decks) {
            deck.SetMonitorVolume(MonitorVolume);
            deck.SetMonitorMix(MonitorMix);
        }
    }

    // Slides the crossfader all the way over, from wherever it is; the whole travel takes two seconds.
    // -1 is towards deck A. A second call takes over from the first.
    private int fade;
    public void AutoCrossfade(int direction) {
        int mine = Interlocked.Increment(ref fade);
        Task.Run(async () => {
            while(Volatile.Read(ref fade) == mine) {
                double next = Crossfader - direction / 100.0;
                SetCrossfader(next);
                if(next is <= 0 or >= 1) break;
                await Task.Delay(20);
            }
        });
    }

    // The settings dialog replaces the whole settings object, so everything read from the old one
    // once has to be read again from the new one.
    public void ApplySettings() {
        PlaybackSettings playback = Program.Settings.Playback;
        EqualizerProfile eq = Program.Settings.EqualizerProfiles.FirstOrDefault(p => p.Name == playback.EqProfile)
                              ?? Program.Settings.EqualizerProfiles[0];
        for(int i = 0; i < Decks.Count; i++) {
            Decks[i].Settings = playback.Players[i];
            Decks[i].EqProfile = eq;
            Decks[i].SetTempoRange(playback.TempoRange);
            Decks[i].MeasureBands();
        }
        AnnounceSettings(true);
    }

    // ---------------------------------------------------------------- loading

    // One track at a time per deck. Of several asked for while one is opening - which over
    // dropbox:// can take seconds - only the last is loaded.
    private sealed class Loader {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Latest;
    }

    private readonly Loader[] loaders;

    private Loader LoaderOf(Deck deck) => loaders[deck == DeckA ? 0 : 1];

    // Off the caller's thread, which is a browser's or the controller's.
    public async Task Load(Deck deck, DFile file) {
        if(Reserve(deck) is Reservation reservation) await Load(reservation, file);
    }

    // A track that is on its way here. It takes its turn now and is loaded when it arrives, unless
    // another has been asked for by then.
    public sealed record Reservation(Deck Deck, int Ticket, bool WasPlaying);

    public Reservation? Reserve(Deck deck) =>
        deck.IsLocked ? null : new(deck, Interlocked.Increment(ref LoaderOf(deck).Latest), deck.IsPlaying);

    // False if the deck did not take it: it was wanted for something else meanwhile, or has started
    // playing, which nobody who dropped a track on a deck at rest meant to interrupt.
    public async Task<bool> Load(Reservation reservation, DFile file) {
        (Deck deck, int ticket, bool wasPlaying) = reservation;
        Loader loader = LoaderOf(deck);

        await loader.Gate.WaitAsync();
        try {
            if(ticket != Volatile.Read(ref loader.Latest) || deck.IsLocked || deck.IsPlaying && !wasPlaying) return false;

            // Loading the track that is already there leaves it where it is.
            bool there = deck.File?.Filename == file.Filename && deck.State != DeckStates.Failed;
            await Task.Run(() => {
                if(there) deck.Reload(file); else deck.Load(file);
            });
            return deck.State != DeckStates.Failed;
        } catch(Exception ex) {
            Program.Logger.LogError(ex, "Could not load a track");
            return false;
        } finally {
            loader.Gate.Release();
        }
    }

    // A track's data has changed: it has been analysed, or edited. Whichever deck has it loaded takes
    // it on, without stopping.
    public async Task Refresh(DFile file) {
        foreach(Deck deck in Decks) {
            if(deck.File?.Filename != file.Filename) continue;

            Loader loader = LoaderOf(deck);
            await loader.Gate.WaitAsync();
            try {
                if(deck.File?.Filename == file.Filename) await Task.Run(() => deck.Reload(file));
            } catch(Exception ex) {
                Program.Logger.LogError(ex, "Could not refresh a loaded track");
            } finally {
                loader.Gate.Release();
            }
        }
    }

    public void RefreshCues(DFile file) {
        foreach(Deck deck in Decks) deck.TakeCues(file);
    }

    // The decks the stream's listeners can hear, in deck order.
    public List<NowPlaying.Deck> OnAir() {
        List<NowPlaying.Deck> onAir = [];
        for(int slot = 0; slot < Decks.Count; slot++) {
            if(Decks[slot].OnAir(slot) is NowPlaying.Deck deck) onAir.Add(deck);
        }
        return onAir;
    }

    // ---------------------------------------------------------------- the pages

    // Every page that is open. They all draw the same decks and none is special to them; one is picked
    // only when the controller asks for what the mixer cannot answer for itself: which track is
    // selected, and whose shift key is down.
    private readonly Lock pagesGate = new();
    private volatile IConsolePage[] pages = [];

    public void Attach(IConsolePage page) {
        lock(pagesGate) pages = [.. pages.Where(p => p != page), page];
    }

    public void Detach(IConsolePage page) {
        lock(pagesGate) pages = [.. pages.Where(p => p != page)];
    }

    // The page that a controller plugged into the computer running Diyokee works with, or null.
    public IConsolePage? MainPage => PageFor(ConsoleSessions.ThisComputer);

    // The one that a controller on the given computer works with. A page there comes first, being what
    // its user is looking at; then the computer that has been connected longest, and of several pages on
    // one computer, the one used last.
    public IConsolePage? PageFor(string computer) => pages
        .Where(p => p.IsThere)
        .OrderBy(p => p.Computer == computer ? 0 : 1)
        .ThenBy(p => p.Turn)
        .ThenByDescending(p => p.LastUsed)
        .FirstOrDefault();

    // Something kept in the settings that every page shows has changed: true if they were saved from the
    // dialog, when it can be anything, and false for one of the switches on the console itself.
    public event Action<bool>? SettingsChanged;
    public void AnnounceSettings(bool saved) => Deck.Raise(SettingsChanged, saved);
}

// What the mixer asks of a page. All of it is called from the controller's thread.
public interface IConsolePage {
    // Whether its browser is connected. The server keeps a page for minutes after that ends.
    bool IsThere { get; }

    // The computer it is on, how long that has been here (ConsoleSessions.TurnOf), and when somebody
    // last clicked or typed on the page.
    string Computer { get; }
    long Turn { get; }
    long LastUsed { get; }

    // Whether what is done on a deck snaps to the beat, which holding shift prevents.
    bool Snap { get; }

    // The Track Properties preview, while that dialog is open.
    Deck? PreviewDeck { get; }

    void ToggleFoldersFiles();
    void ExpandFolder();
    void Browse(int direction);
    void LoadSelectedFile(Deck deck);
}
