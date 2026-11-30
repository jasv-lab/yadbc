namespace Yadbc.Host.Hosting;

/// <summary>
/// Pushes events the window didn't ask for (MCP's open_in_tab) down the open UI sockets. Every
/// window's query socket registers itself while it's connected; normally that's exactly one.
/// </summary>
public sealed class WindowEvents
{
    readonly Lock _lock = new();
    readonly List<Func<object, Task>> _windows = [];

    public IDisposable Register(Func<object, Task> send)
    {
        lock (_lock) _windows.Add(send);
        return new Registration(this, send);
    }

    /// <summary>Sends to every connected window; returns how many there were (0 = no window open).</summary>
    public async Task<int> SendAsync(object payload)
    {
        Func<object, Task>[] windows;
        lock (_lock) windows = [.. _windows];
        foreach (var send in windows) await send(payload);
        return windows.Length;
    }

    sealed class Registration(WindowEvents owner, Func<object, Task> send) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock) owner._windows.Remove(send);
        }
    }
}
