using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json;
using Un4seen.Bass.AddOn.Midi;

namespace Diyokee;

// A controller plugged into another computer. Its page reads it and sends what it says here
// (Components/ClientController.razor.js), and from there on it is treated as the one plugged into this
// computer is: by a profile, on the same decks. Both can be in use at once.
//
// It has a connection of its own rather than Blazor's, so that a platter does not queue behind the
// drawing of a page, nor hold it up.
public sealed class ClientController {
    private readonly Mixer mixer;
    private readonly string computer;
    private readonly MidiTools tools = new();

    // What is held down, and what letting go of it looks like. If the connection goes the release never
    // comes, and a deck would go on playing its cue.
    private readonly Dictionary<(string Section, string Property, int Note), (MidiControllerProfile.MidiMapping Mapping, BASS_MIDI_EVENT Release)> held = [];

    public string Name { get; private set; } = "";
    public string ProfileName { get; private set; } = "";
    public bool HasProfile { get; private set; }

    public event MidiTools.MidiEvent? Heard;

    public ClientController(Mixer mixer, string computer) {
        this.mixer = mixer;
        this.computer = computer;
        tools.OnMidiEvent += Act;
    }

    public void Use(string name, string profileName, MidiControllerProfile? profile) {
        Name = name;
        ProfileName = profileName;
        HasProfile = profile != null;
        LetGo();
        tools.BuildDispatchTable(profile ?? new());
    }

    // One MIDI message as it came from the controller. Only what a control sends: the rest, such as a
    // clock ticking, is not for us.
    public void Receive(byte[] message) {
        if(message.Length is < 2 or > 3 || message[0] is < 0x80 or >= 0xF0 || message.Skip(1).Any(b => b > 0x7F)) return;
        foreach(BASS_MIDI_EVENT e in BassMidi.BASS_MIDI_ConvertEvents(message, BASSMIDIEventMode.BASS_MIDI_EVENTS_STRUCT) ?? []) {
            lock(held) tools.DispatchEvent(e, 0);
        }
    }

    private void Act(string property, string section, MidiControllerProfile.MidiMapping mapping, BASS_MIDI_EVENT midiEvent, double timestamp) {
        if(IsHeldDown(property)) {
            var key = (section, property, midiEvent.param & 0xFF);
            bool packed = midiEvent.eventtype is BASSMIDIEvent.MIDI_EVENT_NOTE or BASSMIDIEvent.MIDI_EVENT_CONTROL;
            if(!packed) key.Item3 = 0;          // all of param is the value
            if(Mixer.MidiVelocity(midiEvent) == 0) held.Remove(key);
            else held[key] = (mapping, new BASS_MIDI_EVENT(midiEvent.eventtype, key.Item3, midiEvent.chan, 0, 0));
        }
        mixer.HandleMidiEvent(property, section, mapping, midiEvent, computer);
        Heard?.Invoke(property, section, mapping, midiEvent, timestamp);
    }

    private static bool IsHeldDown(string property) => property
        is nameof(MidiControllerProfile.PlayerMapping.Cue)
        or nameof(MidiControllerProfile.PlayerMapping.TempoUp)
        or nameof(MidiControllerProfile.PlayerMapping.TempoDown)
        or nameof(MidiControllerProfile.PlayerMapping.JogTouch)
        or nameof(MidiControllerProfile.KeyboardMapping.FirstKey);

    public void LetGo() {
        lock(held) {
            foreach(var (key, (mapping, release)) in held) mixer.HandleMidiEvent(key.Property, key.Section, mapping, release, computer);
            held.Clear();
        }
    }
}

// The controllers of the other computers: one for each, the last to connect.
public static class ClientMidi {
    public const string Route = "/midi";

    // How the browser is told that another page of its computer has taken over, so that it does not
    // connect again and take it back.
    private const WebSocketCloseStatus Replaced = (WebSocketCloseStatus)4001;

    private sealed record Connection(ClientController Controller, WebSocket Socket);
    private static readonly Lock gate = new();
    private static readonly Dictionary<string, Connection> connections = [];

    // What any of them sends, for the settings to learn from.
    public static event MidiTools.MidiEvent? OnMidiEvent;

    // A controller has come, gone or been given another profile.
    public static event Action? Changed;

    public static ClientController? Of(string computer) {
        lock(gate) return connections.TryGetValue(computer, out Connection? connection) ? connection.Controller : null;
    }

    private static MidiControllerProfile? Profile(string name) => Program.MidiControllersProfiles.FirstOrDefault(p => p.Name == name);

    // The profile a controller most likely wants, going by its name. A computer calls it what the maker
    // did, perhaps with more around it, and the profiles have the maker's name in front.
    public static string? Suggest(string controller, IEnumerable<string> profiles) {
        static string Plain(string s) => new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        string name = Plain(controller);
        if(name == "") return null;
        return profiles.Where(p => Plain(p) is { Length: > 0 } plain && (plain.Contains(name) || name.Contains(plain)))
            .OrderByDescending(p => p.Length)
            .FirstOrDefault();
    }

    // The profiles have been edited.
    public static void ReloadProfiles() {
        ClientController[] all;
        lock(gate) all = [.. connections.Values.Select(c => c.Controller)];
        foreach(ClientController c in all) c.Use(c.Name, c.ProfileName, Profile(c.ProfileName));
        Deck.Raise(Changed);
    }

    private sealed class Hello {
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("profile")] public string? Profile { get; set; }
    }

    // Behind ConsoleSessions.Guard, which has already let this computer in.
    //
    // A text message says which controller it is and the profile to use, first of all and whenever that
    // changes. A binary one is a MIDI message.
    public static async Task Handle(HttpContext context) {
        if(!context.WebSockets.IsWebSocketRequest || !IsOurPage(context.Request)) {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string computer = context.Items[ConsoleSessions.ComputerItem] as string ?? ConsoleSessions.ThisComputer;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);

        // Asked often whether it is still there: a computer that drops off the Wi-Fi says nothing, and
        // whatever was being held is held until this notices.
        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext {
            KeepAliveInterval = TimeSpan.FromSeconds(2),
            KeepAliveTimeout = TimeSpan.FromSeconds(4)
        });

        ClientController controller = new(Program.Mixer, computer);
        controller.Heard += (property, section, mapping, e, time) => OnMidiEvent?.Invoke(property, section, mapping, e, time);
        Connection connection = new(controller, socket);
        bool introduced = false;
        byte[] buffer = new byte[1024];
        try {
            while(true) {
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), stop.Token);
                if(result.MessageType == WebSocketMessageType.Close || !result.EndOfMessage) break;

                if(result.MessageType == WebSocketMessageType.Binary) {
                    if(introduced) controller.Receive(buffer[..result.Count]);
                    continue;
                }

                Hello? hello = JsonConvert.DeserializeObject<Hello>(Encoding.UTF8.GetString(buffer, 0, result.Count));
                string profile = hello?.Profile ?? "";
                controller.Use(hello?.Name ?? "", profile, Profile(profile));
                if(!introduced) {
                    introduced = true;
                    TakeOver(computer, connection);
                    Program.Logger.LogInformation($"MIDI controller '{controller.Name}' connected on {computer}, using profile '{profile}'");
                }
                Deck.Raise(Changed);
            }
        } catch(Exception ex) when(ex is WebSocketException or OperationCanceledException or JsonException) {      // it went
        } finally {
            controller.LetGo();
            lock(gate) {
                if(connections.GetValueOrDefault(computer) == connection) connections.Remove(computer);
            }
            if(introduced) {
                Program.Logger.LogInformation($"MIDI controller '{controller.Name}' disconnected on {computer}");
                Deck.Raise(Changed);
            }
        }

        if(socket.State is WebSocketState.CloseReceived or WebSocketState.Open) {
            try {
                using CancellationTokenSource brief = new(1000);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, brief.Token);
            } catch(Exception ex) when(ex is WebSocketException or OperationCanceledException) {
            }
        }
    }

    private static void TakeOver(string computer, Connection connection) {
        Connection? before;
        lock(gate) {
            before = connections.GetValueOrDefault(computer);
            connections[computer] = connection;
        }
        if(before == null) return;

        before.Controller.LetGo();
        _ = Task.Run(async () => {
            try {
                using CancellationTokenSource brief = new(1000);
                await before.Socket.CloseOutputAsync(Replaced, null, brief.Token);
            } catch(Exception) {            // it was gone already
            }
        });
    }

    // A browser lets any site open a WebSocket to any other and only says which one is asking. Without
    // this, a page somewhere on the internet could work the decks from a computer that is let in.
    private static bool IsOurPage(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin, UriKind.Absolute, out Uri? origin)
        && origin.Scheme == request.Scheme
        && string.Equals(origin.Authority, new Uri($"{request.Scheme}://{request.Host}").Authority, StringComparison.OrdinalIgnoreCase);
}
