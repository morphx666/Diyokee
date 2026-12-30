namespace Diyokee;

// Draws a page's share of what the decks are doing, at most about 30 times a second however often it is
// asked, and always once more after the last time. A fader being dragged on one computer changes far
// faster than another needs to see, and every drawing goes out over the network.
public sealed class Paced(Func<Action, Task> dispatch, Action draw) {
    private const int Interval = 33;

    private int queued;
    private long last = -Interval;

    public void Ask() {
        if(Interlocked.Exchange(ref queued, 1) == 0) _ = Draw();
    }

    private async Task Draw() {
        long wait = Volatile.Read(ref last) + Interval - Environment.TickCount64;
        if(wait > 0) await Task.Delay((int)wait);
        await dispatch(() => {
            Volatile.Write(ref last, Environment.TickCount64);
            Volatile.Write(ref queued, 0);          // before drawing, so a change meanwhile gets its own turn
            draw();
        });
    }
}
