using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Diyokee;

// The console over https, on a port of its own beside the plain one. Browsers keep some things from a
// page that is not secure, handing over a MIDI controller among them, and another computer's page only
// is over https.
//
// The port is opened and closed as the settings say while Diyokee runs: Kestrel follows its
// configuration, so nothing has to restart and the decks play on. It is opened after startup rather
// than with the plain port, because one that is taken would keep the whole application from starting.
public static class SecureConsole {
    public enum States { Off, Starting, Running, Failed }

    public static States State { get; private set; } = States.Off;
    public static string Error { get; private set; } = "";

    // Where other computers find it, by address: not every network can look a computer up by name.
    // Null when it is not open.
    public static string? Url => State == States.Running ? $"https://{LocalNetwork.FindHost() ?? "localhost"}:{openPort}" : null;

    private static readonly Endpoints endpoints = new();
    private static readonly SemaphoreSlim applying = new(1, 1);
    private static int openPort;

    public static void Configure(KestrelServerOptions kestrel) {
        kestrel.ConfigureHttpsDefaults(https =>
            https.ServerCertificateSelector = (connection, _) => ConsoleCertificate.For((connection?.LocalEndPoint as IPEndPoint)?.Address));
        kestrel.Configure(new ConfigurationBuilder().Add(endpoints).Build(), reloadOnChange: true);
    }

    // Makes the port what Program.Settings says. The launch message lists the address itself, so it
    // asks for no announcement.
    public static async Task Apply(bool announce = true) {
        await applying.WaitAsync();
        try {
            Settings.HttpsOptions wanted = Program.Settings.Https;
            int port = wanted.Enabled ? wanted.Port : 0;
            if(port == openPort && State != States.Failed) return;

            openPort = 0;
            endpoints.Listen(null);
            if(port == 0) {
                State = States.Off;
                return;
            }

            State = States.Starting;
            // Kestrel only logs a port it could not open, so whether it can is found out first.
            using(Socket probe = new(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true }) {
                if(OperatingSystem.IsWindows()) probe.ExclusiveAddressUse = true;
                probe.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
            }
            ConsoleCertificate.For(null);       // so that a problem with it shows here, not in a browser

            endpoints.Listen(port);
            if(!await Answers(port)) throw new IOException($"Port {port} could not be opened");

            openPort = port;
            State = States.Running;
            if(announce) Program.Logger.LogInformation($"The console is also at {Url}");
        } catch(Exception ex) {
            endpoints.Listen(null);
            Error = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }
                ? $"Port {Program.Settings.Https.Port} is in use by another program or not allowed"
                : ex.Message;
            State = States.Failed;
            Program.Logger.LogError(ex, "Could not open the console's https port");
        } finally {
            applying.Release();
        }
    }

    // Kestrel opens the port in its own time and does not say when it has.
    private static async Task<bool> Answers(int port) {
        // By the clock, not by tries: Windows takes two seconds to say that nothing listens on a port.
        long start = Environment.TickCount64;
        while(Environment.TickCount64 - start < 10_000) {
            try {
                using TcpClient client = new();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return true;
            } catch(SocketException) {
                await Task.Delay(100);
            }
        }
        return false;
    }

    private sealed class Endpoints : ConfigurationProvider, IConfigurationSource {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void Listen(int? port) {
            Data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if(port != null) {
                Data["Endpoints:Console:Url"] = $"https://*:{port}";
                // Over HTTP/2 a page's requests share one connection, and a track being copied in would
                // hold up the faders. Over HTTP/1.1 Blazor's WebSocket has a connection to itself.
                Data["Endpoints:Console:Protocols"] = nameof(HttpProtocols.Http1);
            }
            OnReload();
        }
    }
}

// The certificate the console shows. No public authority vouches for a private address, so it is one we
// sign ourselves and a browser warns about it once. What it remembers of the answer is this very
// certificate, so it is kept, and made again only when it runs out or this computer gets a new address.
public static class ConsoleCertificate {
    private static readonly Lock gate = new();
    private static X509Certificate2? current;
    private static HashSet<IPAddress> addresses = [];

    // In the user's profile rather than beside settings.json: a key must not travel with a copied folder.
    private static string FileName {
        get {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
            return profile == ""
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "https.pfx")
                : Path.Combine(profile, "Diyokee", "https.pfx");
        }
    }

    // The certificate for a connection that came in at this address of ours.
    public static X509Certificate2 For(IPAddress? local) {
        if(local?.IsIPv4MappedToIPv6 == true) local = local.MapToIPv4();
        // The console sends IPv6 to IPv4, so those addresses, which change all the time, are left out.
        if(local?.AddressFamily != AddressFamily.InterNetwork) local = null;

        lock(gate) {
            if(current == null) Use(Load());
            if(current == null || current.NotAfter < DateTime.Now.AddDays(1) || local != null && !addresses.Contains(local)) {
                Use(Create(local));
            }
            return current!;
        }
    }

    private static void Use(X509Certificate2? certificate) {
        // The one before is not disposed of: a connection may be using it.
        current = certificate;
        addresses = [.. AlternativeNames(certificate)?.EnumerateIPAddresses() ?? []];
    }

    private static X509SubjectAlternativeNameExtension? AlternativeNames(X509Certificate2? certificate) =>
        certificate?.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();

    private static X509Certificate2? Load() {
        try {
            return File.Exists(FileName) ? X509CertificateLoader.LoadPkcs12FromFile(FileName, null) : null;
        } catch(Exception ex) {
            Program.Logger.LogWarning($"The console's certificate could not be read and will be made again: {ex.Message}");
            return null;
        }
    }

    private static X509Certificate2 Create(IPAddress? local) {
        string host = LocalNetwork.HostName;
        HashSet<string> names = [host, $"{host}.local", "localhost"];

        // The addresses it had stay in, or a laptop going between two networks would be warned about
        // on every move.
        HashSet<IPAddress> all = [.. addresses, .. OwnAddresses()];
        if(local != null) all.Add(local);

        SubjectAlternativeNameBuilder alternatives = new();
        foreach(string name in names) alternatives.AddDnsName(name);
        foreach(IPAddress address in all) alternatives.AddIpAddress(address);

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new($"CN=Diyokee on {host}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));    // a server
        request.CertificateExtensions.Add(alternatives.Build());

        // macOS turns down any that lasts longer than 825 days.
        using X509Certificate2 made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(800));
        byte[] pfx = made.Export(X509ContentType.Pfx);
        Save(pfx);
        // Loaded back because Windows will not serve with a key that exists only in memory.
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    private static void Save(byte[] pfx) {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            // Deleted first: the access below only applies to a file that is made.
            File.Delete(FileName);
            FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if(!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using FileStream file = new(FileName, options);
            file.Write(pfx);
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            Program.Logger.LogWarning($"The console's certificate could not be kept, so browsers will warn again after a restart: {ex.Message}");
        }
    }

    private static IEnumerable<IPAddress> OwnAddresses() {
        List<IPAddress> found = [IPAddress.Loopback];
        foreach(NetworkInterface card in NetworkInterface.GetAllNetworkInterfaces()) {
            try {
                if(card.OperationalStatus == OperationalStatus.Up) found.AddRange(card.GetIPProperties().UnicastAddresses.Select(a => a.Address));
            } catch(NetworkInformationException) {          // gone since the list was made
            }
        }
        return found.Where(a => a.AddressFamily == AddressFamily.InterNetwork);
    }
}
