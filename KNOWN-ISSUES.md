# Notable missing features and known bugs

Nothing here is a surprise to us - this is the list we work from. If you hit something that is
not on it, please open an issue.

- Accessing shared folders from Linux/macOS appears to be broken - you can still manually type/paste the folder path, but the file browser is lacking support to detect such sources
- Searching is quite limited and a bit buggy - it matches file names only, so an artist or a title that lives in the track's tags rather than in its name will not be found
- Two computers can have the console open at a time, on the same network, and the second has to be let in by the first. Sound always comes out of the computer running Diyokee
- The decks survive closing or reloading the page, but not restarting Diyokee
- Scratching with a hand on the platter is not yet reliable on every controller - some report the touch on and off again while you are still turning, which can drop the scratch mid-gesture
- Resting your palm on the platter to stop the track dead only lands if the controller happens to report the touch while the platter is already still
- Scratching with the mouse is looser than scratching on a controller - the gesture goes through the browser and the render cycle before it reaches the audio engine
- The beat grid cannot follow a track whose beat jumps or whose bar restarts part-way, such as a splice: there is no way to place a second downbeat
- A MIDI controller plugged into another computer works only in Chromium-based browsers, such as Chrome and Edge, and over Diyokee's Secure Connection
- Only one MIDI controller can be used at a time on each computer, and Diyokee holds its input port exclusively while it runs, so nothing else can capture from it
- Most of the included controller profiles were made from published mappings and have not been tried on the controller itself; only the DDJ-SB3's platters were measured on one
- The Traktor Kontrol S4 MK3 does not work: it has no MIDI mode, and Diyokee only speaks MIDI
- Diyokee reads `settings.json` and `controllers/*.json` only at startup, so close it before editing either by hand: while it runs, the next change to any setting overwrites `settings.json`, and pressing Save in the settings dialog overwrites both
- ...and probably many more
