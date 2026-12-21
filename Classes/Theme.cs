using Diyokee.Components;
using Newtonsoft.Json;
using System.Text;

namespace Diyokee {
    // A named set of every colour the app lets you choose: the decks, the VU meters, and the
    // interface palette that app.css declares on :root. One JSON file per theme.
    //
    //   themes/*.json          built in, shipped with the app, read-only from the UI
    //   themes/custom/*.json   saved by the user from the Players panel
    //
    // Two folders rather than a flag in the file, so an upgrade that overwrites themes/ with the
    // new built-ins leaves the user's own alone, and a user theme cannot pass itself off as one
    // that is protected from deletion.
    //
    // Files use friendly keys ("panel-dark", "selection") rather than the CSS variable names
    // ("panel-background-color-dark", "pale-blue"), which describe how app.css grew rather than
    // what anything is for. The slot tables below are the only mapping between the two.
    //
    // Every value passes through ColorPicker.ParseHex on the way in, and only keys in the slot
    // tables are kept, so what reaches the page's <style> is always a known variable set to a
    // #rrggbb - a theme file cannot inject CSS.
    public class Theme {
        public const string DefaultName = "Diyokee";

        // Key: the name in a theme file. Target: where the colour goes - a key of
        // Settings.UIElements for the VU slots, a CSS variable (without the --) for the interface
        // ones. Default: the colour when a theme leaves the slot out, which for the interface is
        // app.css's own value and has to be kept in step with it. Alpha: appended when the colour
        // is written to CSS, for a variable app.css declares translucent - the picker only deals
        // in opaque colours, so the alpha belongs to the slot rather than to the theme.
        public readonly record struct Slot(string Key, string Label, string Group, string Target, string Default, string Hint = "", string Alpha = "");

        // In the order the meter reads: the level from the bottom up, then the two beat dots and
        // the outline drawn round them.
        public static readonly Slot[] VuSlots = [
            new("low", "Low", "Level", "vu-color-low", "#00cc00"),
            new("mid", "Mid", "Level", "vu-color-mid", "#cccc00"),
            new("high", "High", "Level", "vu-color-hi", "#cc0000"),
            new("unlit", "Unlit", "Level", "vu-color-off", "#444444"),
            new("beat-1", "Beat 1", "Beat Dots", "vu-beat1-color", "#ff8888"),
            new("beat-2", "Beat 2", "Beat Dots", "vu-beat2-color", "#0088ff"),
            new("beat-outline", "Outline", "Beat Dots", "vu-beat-border-color", "#111111"),
        ];

        // Panels darkest first, which is the order they stack in: the page, then dialogs and
        // inputs, then the deck and browser panels, then borders and scrollbars.
        public static readonly Slot[] InterfaceSlots = [
            new("background", "Background", "Surfaces", "app-background-color", "#111111", "Behind everything; also the unlit part of a knob"),
            new("panel-deepest", "Deepest", "Surfaces", "panel-background-color-dark-dark", "#222222", "Dialogs, buttons"),
            new("panel-dark", "Dark", "Surfaces", "panel-background-color-dark", "#333333", "Deck headers, inputs, fader tracks"),
            new("panel-light", "Light", "Surfaces", "panel-background-color-light", "#444444", "Deck and browser panels"),
            new("panel-lightest", "Lightest", "Surfaces", "panel-background-color-light-light", "#666666", "Field labels, scrollbars, borders"),

            new("text", "Text", "Text", "text-white", "#cccccc"),
            new("text-muted", "Muted", "Text", "text-gray", "#999999"),

            new("header", "Headers", "Accents", "header-background-color", "#563283", "Title bars and the browser's column headers"),
            new("controls", "Controls", "Accents", "ctrl-highlight-soft", "#4be7fa", "Knob arcs, fader fills, the analysis progress bar", "88"),
            new("highlight", "Highlight", "Accents", "ctrl-highlight", "#81bcb7", "Values and active tabs in dialogs"),
            new("selection", "Selection", "Accents", "pale-blue", "#007bff", "The selected track and folder"),
            new("cue-points", "Cue Points", "Accents", "cue-point-color", "#ff9922"),

            new("primary", "Primary", "Buttons", "primary", "#007bff", "Save buttons, the selected loop length"),
            new("primary-light", "Primary Light", "Buttons", "primary-light", "#00ceff", "Links and secondary captions"),
            new("secondary", "Secondary", "Buttons", "secondary", "#721d1d", "Close buttons, engaged toggles"),
            new("secondary-light", "Secondary Light", "Buttons", "secondary-light", "#ff5600", "Notes and warnings"),
        ];

        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("description")] public string Description { get; set; } = "";

        // One colour per deck, in deck order. A theme with fewer colours than there are decks
        // repeats them.
        [JsonProperty("decks")] public List<string> Decks { get; set; } = [];
        [JsonProperty("vu")] public Dictionary<string, string> Vu { get; set; } = [];
        [JsonProperty("interface")] public Dictionary<string, string> Interface { get; set; } = [];

        [JsonIgnore] public bool BuiltIn { get; private set; }
        [JsonIgnore] public string FilePath { get; private set; } = "";

        private static string ThemesPath => Path.Combine(AppDomain.CurrentDomain.RelativeSearchPath ?? AppDomain.CurrentDomain.BaseDirectory, "themes");
        private static string CustomThemesPath => Path.Combine(ThemesPath, "custom");

        // ---------------------------------------------------------------- Library

        // Built-ins first with the default leading, then the user's, each alphabetically. A file
        // that does not parse is logged and skipped rather than taking the chooser down with it.
        public static List<Theme> LoadAll() {
            List<Theme> builtIn = LoadFolder(ThemesPath, true);
            List<Theme> custom = LoadFolder(CustomThemesPath, false)
                .Where(t => !builtIn.Any(b => SameName(b.Name, t.Name)))
                .ToList();

            return [
                .. builtIn.OrderBy(t => t.Name != DefaultName).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase),
                .. custom.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            ];
        }

        private static List<Theme> LoadFolder(string folder, bool builtIn) {
            List<Theme> themes = [];
            if(!Directory.Exists(folder)) return themes;

            foreach(string file in Directory.GetFiles(folder, "*.json")) {
                try {
                    Theme? theme = JsonConvert.DeserializeObject<Theme>(File.ReadAllText(file));
                    if(theme is null) continue;
                    if(string.IsNullOrWhiteSpace(theme.Name)) theme.Name = Path.GetFileNameWithoutExtension(file);
                    if(themes.Any(t => SameName(t.Name, theme.Name))) continue;

                    theme.BuiltIn = builtIn;
                    theme.FilePath = file;
                    theme.Complete();
                    themes.Add(theme);
                } catch(Exception ex) {
                    Program.Logger?.LogWarning($"Skipping theme '{file}': {ex.Message}");
                }
            }

            return themes;
        }

        // Writes a user theme, replacing the user theme of the same name if there is one. The file
        // name comes from the theme's name but is only storage: the name inside the file is what
        // the chooser shows.
        public static Theme SaveCustom(Theme theme, IEnumerable<Theme> library) {
            Directory.CreateDirectory(CustomThemesPath);

            Theme? existing = library.FirstOrDefault(t => !t.BuiltIn && SameName(t.Name, theme.Name));
            theme.BuiltIn = false;
            theme.FilePath = existing?.FilePath ?? UniqueFilePath(theme.Name);

            File.WriteAllText(theme.FilePath, JsonConvert.SerializeObject(theme, Formatting.Indented));
            return theme;
        }

        public void Delete() {
            if(BuiltIn) throw new InvalidOperationException("Built-in themes cannot be deleted");
            if(File.Exists(FilePath)) File.Delete(FilePath);
        }

        private static string UniqueFilePath(string name) {
            char[] invalid = Path.GetInvalidFileNameChars();
            string stem = new([.. name.Trim().Select(c => invalid.Contains(c) ? '_' : c)]);
            if(stem.Length == 0) stem = "theme";

            string path = Path.Combine(CustomThemesPath, stem + ".json");
            for(int i = 2; File.Exists(path); i++) {
                path = Path.Combine(CustomThemesPath, $"{stem} {i}.json");
            }
            return path;
        }

        public static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

        // ---------------------------------------------------------------- Settings

        // Every slot filled, every colour #rrggbb, every unknown key dropped. Done on load and on
        // capture, so two themes compare by plain string equality and applying one is total: no
        // colour is left over from whatever was showing before it.
        private void Complete() {
            string[] defaultDecks = [.. new Settings.PlaybackSettings().Players.Select(p => p.Color)];
            Decks = [.. Decks.Select(ColorPicker.ParseHex).OfType<string>()];
            if(Decks.Count == 0) Decks = [.. defaultDecks.Select(c => ColorPicker.ParseHex(c)!)];

            Vu = CompleteSlots(Vu, VuSlots);
            Interface = CompleteSlots(Interface, InterfaceSlots);
        }

        private static Dictionary<string, string> CompleteSlots(Dictionary<string, string> values, Slot[] slots) {
            return slots.ToDictionary(s => s.Key, s => ColorPicker.ParseHex(values.GetValueOrDefault(s.Key)) ?? s.Default);
        }

        // The colours a settings object is showing now, as a theme.
        public static Theme Capture(Settings settings, string name) {
            Theme theme = new() {
                Name = name,
                Decks = [.. settings.Playback.Players.Select(p => p.Color)],
                Vu = VuSlots.ToDictionary(s => s.Key, s => settings.UIElements.GetValueOrDefault(s.Target, s.Default)),
                Interface = new(settings.Palette)
            };
            theme.Complete();
            return theme;
        }

        public void ApplyTo(Settings settings) {
            for(int i = 0; i < settings.Playback.Players.Length; i++) {
                settings.Playback.Players[i].Color = Decks[i % Decks.Count];
            }
            foreach(Slot slot in VuSlots) {
                SetVuColor(settings, slot.Target, Vu[slot.Key]);
            }
            settings.Palette = new(Interface);
            settings.Theme = Name;
        }

        // Same colours, whatever the names. Only as many deck colours as there are decks count,
        // so a two-deck setup does not call a four-colour theme modified.
        public bool SameColors(Theme other, int deckCount) {
            return Enumerable.Range(0, deckCount).All(i => Decks[i % Decks.Count] == other.Decks[i % other.Decks.Count])
                && Vu.All(kv => other.Vu.GetValueOrDefault(kv.Key) == kv.Value)
                && Interface.All(kv => other.Interface.GetValueOrDefault(kv.Key) == kv.Value);
        }

        // The dimmed band a meter draws in "Both" mode uses the -alt colours, which are the level
        // colours plus alpha, so setting a level colour sets its -alt as well.
        public static void SetVuColor(Settings settings, string key, string color) {
            settings.UIElements[key] = color;
            if(key.StartsWith("vu-color-") && key != "vu-color-off") {
                settings.UIElements[key + "-alt"] = color + (color.Length > 4 ? "88" : "8");
            }
        }

        // The colour an interface slot shows under this palette.
        public static string PaletteColor(Settings settings, Slot slot) {
            return ColorPicker.ParseHex(settings.Palette.GetValueOrDefault(slot.Key)) ?? slot.Default;
        }

        // CSS custom property declarations for a palette: the body of the :root rule the main
        // console writes, and the inline style that scopes a palette to the settings preview.
        // Slots the palette leaves out are not written, so app.css's value stands.
        public static string ToCssDeclarations(Dictionary<string, string> palette) {
            StringBuilder css = new();
            foreach(Slot slot in InterfaceSlots) {
                string? color = ColorPicker.ParseHex(palette.GetValueOrDefault(slot.Key));
                if(color is null) continue;

                css.Append($"--{slot.Target}: {color}{slot.Alpha}; ");

                // Hovering a selected autocomplete item; app.css has it as a darker selection blue.
                if(slot.Key == "selection") css.Append($"--pale-blue-hover: color-mix(in srgb, {color}, #000 30%); ");
            }
            return css.ToString();
        }
    }
}
