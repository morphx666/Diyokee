using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Diyokee;

// Who may open the console. One IP address is one user however many tabs it has, and there is room
// for MaxComputers of them. A computer that is refused never gets as far as a page: Guard answers it
// before Blazor sees the request.
//
// The computer running Diyokee may always join, and so may the first one while nobody is there, or a
// Diyokee with no screen of its own could never be opened. Anybody else waits until somebody already in
// answers for them.
//
// The address says which computer is asking, not who is sitting at it. It keeps a home network's
// other devices from landing on the decks; it is not a lock.
public sealed class ConsoleSessions {
    public const int MaxComputers = 2;

    // How long a place is kept for a computer with nothing connected: between its page and that
    // page's connection, and through a reload.
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    public enum Verdicts { Welcome, Waiting, Refused, Full, Outside, NeedsIPv4 }

    // Every address of the computer Diyokee runs on, so it is one user whether it connects as
    // localhost or by its network address.
    public const string ThisComputer = "this computer";

    private sealed class Place {
        public int Connections;
        public DateTimeOffset LastSeen;
        public long Turn;               // lower for whoever has been here longer
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Place> places = [];
    private long turns;

    // Who has been let in or turned away, until Diyokee is restarted. Having been in counts as let in:
    // whoever was here first must not have to ask the guest after losing the network for a moment.
    private readonly Dictionary<string, bool> answers = [];

    // Who is waiting for an answer, and when each last said so.
    private readonly Dictionary<string, DateTimeOffset> asking = [];
    private readonly TimeProvider clock;
    private readonly Func<IReadOnlyList<UnicastIPAddressInformation>> ownAddresses;

    public ConsoleSessions(TimeProvider? clock = null) {
        this.clock = clock ?? TimeProvider.System;
        ownAddresses = ReadOwnAddresses;
    }

    // Asks for a place, taking one if there is room.
    public Verdicts Enter(IPAddress? remote, IPAddress? local, out string who) {
        (Verdicts verdict, who) = Identify(remote, local);
        if(verdict != Verdicts.Welcome) return verdict;
        return TakePlace(who, 0);
    }

    // Held for as long as a tab's connection lasts. Null if it may not come in.
    public IDisposable? Connect(string who) => TakePlace(who, 1) == Verdicts.Welcome ? new Connection(this, who) : null;

    private Verdicts TakePlace(string who, int connections) {
        lock(gate) {
            DateTimeOffset now = Tidy();

            if(!places.TryGetValue(who, out Place? place)) {
                bool answered = answers.TryGetValue(who, out bool allowed);
                if(answered && !allowed) return Verdicts.Refused;
                if(places.Count >= MaxComputers) return Verdicts.Full;
                if(!answered && who != ThisComputer && places.Count > 0) return Verdicts.Waiting;
                places[who] = place = new() { Turn = ++turns };
                answers[who] = true;
            }
            asking.Remove(who);
            place.Connections += connections;
            place.LastSeen = now;
            return Verdicts.Welcome;
        }
    }

    // Forgets whoever has left. The gate must be held.
    private DateTimeOffset Tidy() {
        DateTimeOffset now = clock.GetUtcNow();
        foreach(string gone in places.Where(p => p.Value.Connections == 0 && now - p.Value.LastSeen >= Grace).Select(p => p.Key).ToList()) {
            places.Remove(gone);
        }
        foreach(string gone in asking.Where(a => now - a.Value >= Grace).Select(a => a.Key).ToList()) asking.Remove(gone);
        return now;
    }

    // ---------------------------------------------------------------- letting somebody in

    // The computers that have a place, longest here first, and those waiting to be let in.
    public (string[] Here, string[] Asking) Now() {
        lock(gate) {
            Tidy();
            return ([.. places.OrderBy(p => p.Value.Turn).Select(p => p.Key)], [.. asking.Keys.Order()]);
        }
    }

    public void Answer(string who, bool allow) {
        lock(gate) {
            if(places.ContainsKey(who)) return;         // already in, by somebody else's answer
            answers[who] = allow;
            asking.Remove(who);
        }
    }

    // Where a computer stands among those here: the lowest has been here longest.
    public long TurnOf(string who) {
        lock(gate) return places.TryGetValue(who, out Place? place) ? place.Turn : long.MaxValue;
    }

    // Held open by the page of a computer that is waiting, so that closing it withdraws the request.
    // Answered as soon as there is something to say, and now and then regardless, or a server that is
    // closing would wait for it.
    private const string JoinRoute = "/join";
    private static readonly TimeSpan AskAgain = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(15);

    private async Task WaitForAnswer(HttpContext context, string who) {
        long start = Environment.TickCount64;
        Verdicts verdict = Verdicts.Waiting;
        try {
            while(verdict == Verdicts.Waiting && Environment.TickCount64 - start < LongestWait.TotalMilliseconds) {
                lock(gate) asking[who] = clock.GetUtcNow();
                await Task.Delay(AskAgain, context.RequestAborted);
                verdict = TakePlace(who, 0);
            }
        } catch(OperationCanceledException) {
            lock(gate) asking.Remove(who);
            return;
        }
        if(verdict != Verdicts.Waiting) {
            lock(gate) asking.Remove(who);
        }
        context.Response.StatusCode = verdict == Verdicts.Waiting ? StatusCodes.Status202Accepted : StatusCodes.Status200OK;
    }

    private sealed class Connection(ConsoleSessions sessions, string who) : IDisposable {
        private int left;

        public void Dispose() {
            if(Interlocked.Exchange(ref left, 1) == 1) return;
            lock(sessions.gate) {
                if(!sessions.places.TryGetValue(who, out Place? place)) return;
                place.Connections--;
                place.LastSeen = sessions.clock.GetUtcNow();
            }
        }
    }

    // ---------------------------------------------------------------- addresses

    // Who an address belongs to, and whether it is one we talk to at all.
    public (Verdicts Verdict, string Who) Identify(IPAddress? remote, IPAddress? local) {
        if(remote == null) return (Verdicts.Welcome, ThisComputer);          // not a network connection
        remote = Normalise(remote);
        if(IPAddress.IsLoopback(remote) || local != null && remote.Equals(Normalise(local))) return (Verdicts.Welcome, ThisComputer);

        var own = ownAddresses();
        if(own.Any(a => Normalise(a.Address).Equals(remote))) return (Verdicts.Welcome, ThisComputer);
        if(!IsOnLocalNetwork(remote, own)) return (Verdicts.Outside, remote.ToString());

        // A computer has several IPv6 addresses and changes them as it goes, so over IPv6 one could
        // pass for many.
        if(remote.AddressFamily != AddressFamily.InterNetwork) return (Verdicts.NeedsIPv4, remote.ToString());
        return (Verdicts.Welcome, remote.ToString());
    }

    // The same address always written the same way: IPv4 dressed up as IPv6, and IPv6 with the name
    // of a network card attached, both arrive that way from a socket.
    private static IPAddress Normalise(IPAddress address) {
        if(address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(address.GetAddressBytes()) : address;
    }

    // The ranges set aside for private networks, and whatever network this computer is on.
    private static bool IsOnLocalNetwork(IPAddress address, IReadOnlyList<UnicastIPAddressInformation> own) {
        byte[] b = address.GetAddressBytes();
        if(address.AddressFamily == AddressFamily.InterNetwork) {
            if(b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254) return true;
        } else if(address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal) {
            return true;
        }

        foreach(UnicastIPAddressInformation a in own) {
            if(a.Address.AddressFamily == address.AddressFamily && a.PrefixLength > 0 && SamePrefix(b, a.Address.GetAddressBytes(), a.PrefixLength)) return true;
        }
        return false;
    }

    private static bool SamePrefix(byte[] a, byte[] b, int bits) {
        for(int i = 0; i < a.Length && bits > 0; i++, bits -= 8) {
            int mask = bits >= 8 ? 0xFF : 0xFF << (8 - bits) & 0xFF;
            if((a[i] & mask) != (b[i] & mask)) return false;
        }
        return true;
    }

    // Read again now and then: a laptop changes networks.
    private IReadOnlyList<UnicastIPAddressInformation> known = [];
    private long knownAt = long.MinValue;
    private IReadOnlyList<UnicastIPAddressInformation> ReadOwnAddresses() {
        lock(gate) {
            long now = Environment.TickCount64;
            if(knownAt != long.MinValue && now - knownAt < 10_000) return known;

            List<UnicastIPAddressInformation> found = [];
            foreach(NetworkInterface card in NetworkInterface.GetAllNetworkInterfaces()) {
                try {
                    if(card.OperationalStatus == OperationalStatus.Up) found.AddRange(card.GetIPProperties().UnicastAddresses);
                } catch(NetworkInformationException) {          // gone since the list was made
                }
            }
            known = found;
            knownAt = now;
            return known;
        }
    }

    // This computer's IPv4 address on the network card a connection came in through.
    private string? IPv4Beside(IPAddress? local) {
        if(local == null) return null;
        local = Normalise(local);
        foreach(NetworkInterface card in NetworkInterface.GetAllNetworkInterfaces()) {
            var addresses = card.GetIPProperties().UnicastAddresses;
            if(!addresses.Any(a => Normalise(a.Address).Equals(local))) continue;
            return addresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
        }
        return null;
    }

    // ---------------------------------------------------------------- the door

    // Which computer a request came from, left on it for the page that is about to be made.
    public const string ComputerItem = "Diyokee.Computer";

    // Middleware, in front of the page, of Blazor's own connection, of the tracks a page sends and of its
    // MIDI controller, so a computer that is not welcome gets no console and one that reconnects is asked again.
    public async Task Guard(HttpContext context, RequestDelegate next) {
        bool blazor = context.Request.Path.StartsWithSegments("/_blazor");
        bool import = context.Request.Path.StartsWithSegments(ImportedTracks.Route);
        bool midi = context.Request.Path.StartsWithSegments(ClientMidi.Route);
        bool join = context.Request.Path == JoinRoute;
        if(!blazor && !import && !midi && !join && context.Request.Path != "/") {
            await next(context);
            return;
        }

        ConnectionInfo connection = context.Connection;
        Verdicts verdict = Enter(connection.RemoteIpAddress, connection.LocalIpAddress, out string who);
        context.Items[ComputerItem] = who;

        if(join) {
            context.Response.Headers.CacheControl = "no-store";
            if(verdict == Verdicts.Waiting) await WaitForAnswer(context, who);
            return;                 // anything else is told by the page, which is asked for again
        }

        if(verdict == Verdicts.Welcome) {
            // The request that carries the circuit lasts as long as the tab is connected. All of Blazor's
            // are counted, rather than that one picked out: context.WebSockets cannot tell this early in
            // the pipeline and always says no, and a browser without WebSockets polls instead.
            if(blazor || midi) {
                using IDisposable? place = Connect(who);
                if(place != null) await next(context);
                else context.Response.StatusCode = StatusCodes.Status403Forbidden;
            } else {
                await next(context);
            }
            return;
        }

        if(verdict == Verdicts.NeedsIPv4 && !blazor && !import && !midi && IPv4Beside(connection.LocalIpAddress) is string host) {
            context.Response.Redirect($"{context.Request.Scheme}://{host}:{connection.LocalPort}/");
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.Headers.CacheControl = "no-store";
        if(blazor || import || midi) return;

        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(verdict switch {
            Verdicts.Waiting => Page("Waiting to be let in", "Somebody already using Diyokee has to allow it.", false, WaitScript),
            Verdicts.Refused => Page("You were not let in", "This is remembered until Diyokee is restarted.", false),
            Verdicts.Full => Page("Diyokee is already in use by two computers", "Close it on one of them first.", true),
            Verdicts.NeedsIPv4 => Page("Please use the other kind of address", "Open Diyokee by its IPv4 address, the one that looks like 192.168.1.20.", false),
            _ => Page("Diyokee can only be used from its own network", "", false)
        });
    }

    // Asks, and asks again if nobody has answered yet; then loads whatever the answer leads to.
    private const string WaitScript = $$"""
        <script>
            (async () => {
                for(;;) {
                    try {
                        const answer = await fetch("{{JoinRoute}}", { cache: "no-store" });
                        if(answer.status !== 202) return location.reload();
                    } catch {
                        await new Promise(r => setTimeout(r, 2000));
                    }
                }
            })();
        </script>
        """;

    private static string Page(string title, string detail, bool tryAgain, string script = "") => $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>Diyokee</title>
            <style>
                body { margin: 0; min-height: 100vh; display: flex; flex-direction: column; align-items: center; justify-content: center;
                       gap: 1rem; padding: 1rem; box-sizing: border-box; text-align: center;
                       background: #222; color: #ccc; font-family: system-ui, sans-serif; }
                h1 { margin: 0; font-size: 1.4rem; font-weight: 500; }
                p { margin: 0; color: #999; }
                a { color: #fff; background: #007bff; padding: 0.5rem 1.2rem; text-decoration: none; }
            </style>
        </head>
        <body>
            <h1>{{title}}</h1>
            <p>{{detail}}</p>
            {{(tryAgain ? "<a href=\"/\">Try again</a>" : "")}}
            {{script}}
        </body>
        </html>
        """;
}

// Tells the parts of one page that its browser has gone. The server keeps the page for minutes after
// that in case the browser comes back, and whatever was being held on a deck must not wait that long.
public sealed class ConsoleConnection : CircuitHandler {
    public event Action? Lost;

    // The computer its browser is on, as ConsoleSessions knows it. Set by Routes.
    public string Computer { get; set; } = "";

    private volatile bool isUp;
    public bool IsUp => isUp;

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken) {
        isUp = true;
        return Task.CompletedTask;
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken) {
        isUp = false;
        Deck.Raise(Lost);
        return Task.CompletedTask;
    }
}
