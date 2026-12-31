# Using Diyokee

The controls are the usual ones. What is worth knowing:

- The music does not depend on the page: reload it, or close it and come back, and the decks are as you left them - still playing.
- Load a track by dragging it onto a player or selecting it and clicking <img src="https://raw.githubusercontent.com/morphx666/Diyokee/refs/heads/master/wwwroot/images/readme/eject.svg" width="12">, or with `Shift+Ctrl+A` / `Shift+Ctrl+B`. `Shift+Ctrl+S` opens Settings.
- Drag audio files from your computer onto a deck to load them, or onto a local folder to add them to it.
- Open Diyokee on a second computer on your network to mix together, at the address it prints when it starts: once you press Allow, you both control the same decks.
- **Holding `Shift` suppresses beat snapping** wherever it would otherwise apply - setting the cue, jumping, dragging the playhead.
- Faders and knobs take the scroll wheel as well as click and drag.
- The EQ can use the frequencies of popular mixing consoles: pick one under Settings > Playback > Equalizer Profile.
- Hold <img src="https://raw.githubusercontent.com/morphx666/Diyokee/refs/heads/master/wwwroot/images/readme/forward-step.svg" width="12"> to play from the deck's cue point; let go and it returns there. After moving the playhead, pressing it sets the cue to the nearest beat (hold `Shift` for the exact spot), where it stays until you move the playhead and press it again. The Cue tab keeps as many named cue points as you like.
- Use the Jump and Cue buttons to switch between the Loop/Jump and Cue tabs.
  ![image](https://github.com/user-attachments/assets/0487c141-c905-4c06-971a-43369ebf5403)
- The search box under the file list is recursive and matches file names.
- Settings > Playback > Color by frequency colors the waveforms by what is in them: red lows, green mids, blue highs.
- Drag the synced waveform to scratch. Touch and release behaviour is under Settings > Playback.
- Double-click a track for Track Properties.
  ![image](https://github.com/user-attachments/assets/ca1c7bf1-2785-458c-be03-500d362e8cde)
- In Track Properties, the Grid row edits the track's beat grid:
  - **Edit** - drag any beat line onto the audio it belongs on. Hover a beat and click **+** to pin it as a reference; nothing before a reference can move.
  - **Auto** - measures the track and corrects the grid for you, including the BPM if that was the error. It leaves the track alone when it cannot follow it.
  - **Reset** - undo every grid change.
  - Changing the downbeat moves the whole grid with it, and changing the BPM never changes how fast the track plays. To correct the BPM of a track that already has markers, prefer **Reset** and then **Auto**.
- The **FX** button above the decks opens each deck's effects: reverb, delay, flanger and a beat chopper. Closed, the row is just their on/off switches.
  - Delay and flanger times are in beats, and follow the track's grid and the tempo fader.
  - Switching the delay or reverb off, or stopping the deck, lets the tail ring out rather than cutting it.
  - The chopper's grid has a column per step: light the beat that step should play, or none for silence. **Pattern** has presets to start from.
  - Double-click a knob to reset it.
  ![image](https://raw.githubusercontent.com/morphx666/Diyokee/refs/heads/master/site/img/fx.webp)
- Settings > Audio > Stream, off by default, serves the master output on a port of its own. Open its address in a browser for a page with a player and the track, or both tracks during a mix; media players use the same address followed by the mount point (`/stream`).
- MIDI controllers are configured under Settings > MIDI: pick the device, then its profile, or build one for it.
  - Profiles are included for the Pioneer DJ DDJ-FLX4, DDJ-400, DDJ-200, DDJ-SB2, DDJ-SB3 and XDJ-RR; the Hercules DJControl Starlight and Inpulse 200, 300 and 500; the Numark Mixtrack Pro FX, Mixtrack Platinum FX, DJ2GO2 Touch and Party Mix; and the Traktor Kontrol S2 MK3 and S3.
  - The Traktor S2 MK3 and S3 have to be in MIDI mode: hold the left **FLX** button while plugging in the USB cable. They need their latest firmware.
  - If the platter moves the track too far or too little, learn **Scratch** and **Bend (rim)** again: that measures it.
  - If a fader works backwards, hover its cell and click the **⇄**.
  - Click a control's cell and move or press it on the controller to learn it; hover a learned cell and click its **×** to clear it.
  - Deck actions have a column per deck. Search, or show only what is **Unmapped**, to work through a new controller.
  - A controller can also be plugged into another computer that has Diyokee open. **This works only in Chromium-based browsers, such as Chrome and Edge.** Turn on Settings > General > Secure Connection, open the `https` address it shows on that computer, and choose the controller there under Settings > MIDI.
  - Every effect switch and knob can be mapped. The beat lengths (delay time, flanger rate, chopper step) take a knob, an endless encoder or a button.
  ![image](https://raw.githubusercontent.com/morphx666/Diyokee/refs/heads/master/site/img/midi.webp)
