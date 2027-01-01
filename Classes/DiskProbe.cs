using System.Collections.Concurrent;

namespace Diyokee;

// Asks the disk something that may never be answered. A network drive whose server has stopped responding
// keeps whoever touches it waiting for as long as that lasts, and not even ending the process gets out of
// it. So nothing that draws a page may ask directly: it asks here, and goes on without the answer.
public static class DiskProbe {
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private static readonly ConcurrentDictionary<string, Lazy<Task<object?>>> asking = new();

    // Answered is false if nothing came back in time. The question must not throw for an ordinary "no".
    // While one with this key is still waiting no other is asked, so a dead drive holds one thread
    // however many times it is tried.
    public static async Task<(bool Answered, T? Value)> Ask<T>(string key, Func<T> question) {
        Lazy<Task<object?>> asked = asking.GetOrAdd(key, _ => new(() => Start(key, question)));
        try {
            return (true, (T?)await asked.Value.WaitAsync(Patience));
        } catch(TimeoutException) {
            return (false, default);
        }
    }

    // On a thread of its own, since it may be a long time coming back: the pool's are for everybody.
    private static Task<object?> Start<T>(string key, Func<T> question) => Task.Factory.StartNew(() => {
        try {
            return (object?)question();
        } finally {
            asking.TryRemove(key, out _);
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public static Task<(bool Answered, bool Value)> FolderExists(string path) => Ask($"exists {path}", () => Directory.Exists(path));
}
