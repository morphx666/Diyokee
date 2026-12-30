using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.FileProviders;

namespace Diyokee {
    // The web server on the stream's port: the MP3 stream at the mount point, for media players,
    // and at / a page with a player and what is playing, for everyone else (StreamPage/).
    //
    // It is a host of its own rather than a route on the console's, because the console has no
    // login: whoever can open it can work the decks. This port is the one that gets shared, so
    // nothing but what Handle lists can be reached through it. Having the page and the audio on one
    // origin also means one port to open, and no https page refused an http stream.
    //
    // It serves the audio itself, rather than leaving that to BASS's own server, for the same
    // reason: BASS would need a second port.
    public static class StreamServer {
        // How much audio a new listener is sent at once, so playback starts right away and has
        // something in hand when the network hiccups. It is also how far behind the decks they
        // hear, so it is kept short. The floor is for the low bitrates: Chromium does not start
        // with less than 33 KB.
        private const int BurstSeconds = 2;
        private const int MinBurstBytes = 36_000;

        // A listener this far behind is not keeping up. It is dropped, to reconnect at the live
        // edge, rather than have its backlog grow for as long as it stays.
        private const double MaxBacklogSeconds = 30;

        private sealed class Listener {
            public readonly Channel<byte[]> Queue = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
            public long Queued;
        }

        // Where the console's fonts and icon come from; set once at startup.
        public static IFileProvider? Assets { get; set; }

        private static readonly Lock gate = new();
        private static readonly List<Listener> listeners = [];
        private static readonly Queue<byte[]> recent = [];
        private static long recentBytes;
        private static int bytesPerSecond, burstBytes;
        private static string mount = "";
        private static WebApplication? host;

        // Throws SocketException or AddressInUseException when the port cannot be had.
        public static void Start(int port, string mountPoint, int bitrate) {
            Stop();

            mount = mountPoint.Trim('/');
            if(mount == "") mount = "stream";
            bytesPerSecond = bitrate * 1000 / 8;
            burstBytes = Math.Max(BurstSeconds * bytesPerSecond, MinBurstBytes);

            // Empty, so it picks up none of the console's configuration: not its urls, not its
            // certificate, not its logging.
            WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(options => {
                options.AddServerHeader = false;
                options.ListenAnyIP(port);
            });
            builder.Services.AddSingleton<IHostLifetime, NoLifetime>();

            WebApplication app = builder.Build();
            app.Run(Handle);

            // Off the caller's context: this is reached from the settings dialog, whose renderer
            // must not be waited on from itself.
            try {
                Task.Run(() => app.StartAsync()).GetAwaiter().GetResult();
            } catch(Exception ex) {
                Task.Run(async () => await app.DisposeAsync()).GetAwaiter().GetResult();
                if(ex.InnerException is AddressInUseException inUse) throw inUse;
                if(ex.InnerException is SocketException socket) throw socket;
                throw;
            }
            host = app;
        }

        public static void Stop() {
            WebApplication? app = host;
            host = null;

            lock(gate) {
                foreach(Listener l in listeners) l.Queue.Writer.TryComplete();
                listeners.Clear();
                recent.Clear();
                recentBytes = 0;
            }

            // Waited for, because the usual next step is to start again on the same port.
            if(app != null) Task.Run(async () => {
                using CancellationTokenSource patience = new(TimeSpan.FromSeconds(2));
                try { await app.StopAsync(patience.Token); } catch(OperationCanceledException) { }
                await app.DisposeAsync();
            }).GetAwaiter().GetResult();
        }

        // A piece of the encoder's output, on the encoder's thread.
        public static void Broadcast(IntPtr buffer, int length) {
            if(length <= 0) return;
            byte[] block = new byte[length];
            Marshal.Copy(buffer, block, 0, length);

            lock(gate) {
                recent.Enqueue(block);
                recentBytes += length;
                while(recentBytes - recent.Peek().Length >= burstBytes) recentBytes -= recent.Dequeue().Length;

                for(int i = listeners.Count - 1; i >= 0; i--) {
                    Listener l = listeners[i];
                    if(Interlocked.Add(ref l.Queued, length) > MaxBacklogSeconds * bytesPerSecond) {
                        l.Queue.Writer.TryComplete();
                        listeners.RemoveAt(i);
                    } else {
                        l.Queue.Writer.TryWrite(block);
                    }
                }
            }
        }

        // ---------------------------------------------------------------- requests

        private static Task Handle(HttpContext context) {
            HttpRequest request = context.Request;
            HttpResponse response = context.Response;
            response.Headers.XContentTypeOptions = "nosniff";

            if(!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) {
                response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return Task.CompletedTask;
            }

            string path = request.Path.Value ?? "/";
            if(path.TrimEnd('/').Equals($"/{mount}", StringComparison.OrdinalIgnoreCase)) return SendStream(context);

            switch(path) {
                case "/": return SendPage(response);
                case "/_page/page.css": return SendText(response, "text/css", Embedded("page.css"));
                case "/_page/page.js": return SendText(response, "text/javascript", Embedded("page.js"));
                case "/_page/now": return SendNow(response);
                case "/_page/wave": return SendWave(response, request.Query["id"].ToString());
                case "/_page/montserrat.ttf": return SendAsset(response, "font/ttf", "fonts/Montserrat/Montserrat-VariableFont_wght.ttf");
                case "/_page/jetbrains-mono.ttf": return SendAsset(response, "font/ttf", "fonts/JetBrains_Mono/JetBrainsMono-VariableFont_wght.ttf");
                case "/_page/icon.png":
                case "/favicon.ico": return SendAsset(response, "image/png", "images/app-icon.png");
            }

            response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        private static async Task SendStream(HttpContext context) {
            HttpResponse response = context.Response;
            response.ContentType = "audio/mpeg";
            response.Headers.CacheControl = "no-cache, no-store";
            response.Headers.AcceptRanges = "none";
            response.Headers["icy-name"] = "Diyokee";
            response.Headers["icy-br"] = (bytesPerSecond * 8 / 1000).ToString();
            if(HttpMethods.IsHead(context.Request.Method)) return;

            Listener listener = new();
            lock(gate) {
                // Stopped while this request was on its way in: nobody would ever end it.
                if(host == null) return;
                byte[] burst = FromFirstFrame([.. recent.SelectMany(block => block)]);
                listener.Queued = burst.Length;
                listener.Queue.Writer.TryWrite(burst);
                listeners.Add(listener);
            }

            try {
                await foreach(byte[] block in listener.Queue.Reader.ReadAllAsync(context.RequestAborted)) {
                    await response.Body.WriteAsync(block, context.RequestAborted);
                    Interlocked.Add(ref listener.Queued, -block.Length);
                }
            } catch(Exception ex) when(ex is OperationCanceledException or IOException) {
                // They closed the tab.
            } finally {
                lock(gate) listeners.Remove(listener);
            }
        }

        // The encoder's blocks end wherever they end, and a stream that opens in the middle of a frame
        // can cost a listener dearly: Chromium sat through 128 KB of it before playing, which is
        // eleven seconds at 96 kbps. A frame counts as one if another follows where it says it ends,
        // since the bytes that mark one also turn up in the audio.
        private static byte[] FromFirstFrame(byte[] data) {
            for(int i = 0; i < data.Length; i++) {
                int length = FrameLength(data, i);
                if(length > 0 && FrameLength(data, i + length) > 0) return data[i..];
            }
            return data;
        }

        // Of the MPEG-1 layer III frame starting there, or 0 if none does. That is all LAME writes at
        // the mixers' sampling rate.
        private static readonly int[] frameBitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
        private static readonly int[] frameRates = [44100, 48000, 32000, 0];
        private static int FrameLength(byte[] data, int at) {
            if(at + 2 >= data.Length || data[at] != 0xFF || (data[at + 1] & 0xFE) != 0xFA) return 0;
            int bitrate = frameBitrates[data[at + 2] >> 4], rate = frameRates[(data[at + 2] >> 2) & 3];
            return bitrate == 0 || rate == 0 ? 0 : 144000 * bitrate / rate + ((data[at + 2] >> 1) & 1);
        }

        private static Task SendNow(HttpResponse response) {
            response.Headers.CacheControl = "no-store";
            return response.WriteAsJsonAsync(new { Burst = (double)burstBytes / bytesPerSecond, Decks = NowPlaying.Decks() });
        }

        private static Task SendWave(HttpResponse response, string id) {
            response.Headers.CacheControl = "no-store";
            int[]? wave = NowPlaying.Wave(id);
            if(wave != null) return response.WriteAsJsonAsync(wave);
            response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        // In the DJ's own theme, as it is at the time of the visit.
        private static Task SendPage(HttpResponse response) {
            response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'none'";
            return SendText(response, "text/html", Embedded("index.html")
                .Replace("/*theme*/", Theme.ToCssDeclarations(Program.Settings.Palette))
                .Replace("{{mount}}", WebUtility.HtmlEncode(mount)));
        }

        private static Task SendText(HttpResponse response, string type, string text) {
            response.ContentType = $"{type}; charset=utf-8";
            response.Headers.CacheControl = "no-cache";
            return response.WriteAsync(text);
        }

        private static async Task SendAsset(HttpResponse response, string type, string path) {
            IFileInfo? file = Assets?.GetFileInfo(path);
            if(file is not { Exists: true }) {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            response.ContentType = type;
            response.ContentLength = file.Length;
            response.Headers.CacheControl = "public, max-age=86400";
            if(HttpMethods.IsHead(response.HttpContext.Request.Method)) return;
            await using Stream stream = file.CreateReadStream();
            await stream.CopyToAsync(response.Body, response.HttpContext.RequestAborted);
        }

        private static string Embedded(string name) {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"StreamPage/{name}")!;
            using StreamReader reader = new(stream);
            return reader.ReadToEnd();
        }

        // The default lifetime listens for Ctrl+C, which is the console host's to handle.
        private sealed class NoLifetime : IHostLifetime {
            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
