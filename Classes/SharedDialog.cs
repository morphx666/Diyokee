namespace Diyokee;

// A dialog only one page may have open at a time, whoever is using it: Settings, because two copies
// being edited would undo each other, and Track Properties, because its preview plays in the
// headphones and there is one pair.
public sealed class SharedDialog {
    public static readonly SharedDialog Settings = new();
    public static readonly SharedDialog TrackProperties = new();

    private sealed class Hold(SharedDialog dialog, Func<bool> isThere, Action taken) : IDisposable {
        public bool IsThere => isThere();
        public void Take() => taken();
        public void Dispose() => Interlocked.CompareExchange(ref dialog.holder, null, this);
    }

    private readonly Lock gate = new();
    private Hold? holder;

    // Null if somebody else has it open; otherwise it is the caller's until disposed. A page whose
    // browser has gone does not count: isThere says so, and it is told through taken that it no longer
    // has the dialog, in case the browser comes back.
    public IDisposable? TryOpen(Func<bool> isThere, Action taken) {
        Hold mine = new(this, isThere, taken);
        Hold? previous;
        lock(gate) {
            previous = holder;
            if(previous is { IsThere: true }) return null;
            holder = mine;
        }
        previous?.Take();
        return mine;
    }
}
