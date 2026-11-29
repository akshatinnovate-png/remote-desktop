using System.Collections.Concurrent;

namespace RemoteDesktop.Agent;

// Windows shows different "desktops": the normal one ("Default"), and the secure
// one ("Winlogon") used by the lock screen, sign-in screen and admin prompts.
// A thread can only see and control the desktop it is attached to, so all
// capture and input runs on this one thread, which re-attaches itself to
// whichever desktop is currently showing before every job.
// (Switching to Winlogon only succeeds when running as SYSTEM, i.e. via the service.)
sealed class DesktopThread : IDisposable
{
    readonly BlockingCollection<Action> _jobs = new();
    readonly Thread _thread;
    IntPtr _desktop = IntPtr.Zero;

    public string DesktopName { get; private set; } = "Default";

    public DesktopThread()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Desktop" };
        _thread.Start();
    }

    public Task<T> Invoke<T>(Func<T> fn)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Add(() =>
        {
            try
            {
                tcs.SetResult(fn());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    public void Post(Action fn) => _jobs.Add(() =>
    {
        try
        {
            fn();
        }
        catch (Exception ex)
        {
            Core.Log.Write($"[desktop] {ex.Message}");
        }
    });

    void Run()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            SyncDesktop();
            job();
        }
    }

    void SyncDesktop()
    {
        var input = Native.OpenInputDesktop(0, false, Native.DESKTOP_ALL);
        if (input == IntPtr.Zero) return; // e.g. not SYSTEM and the secure desktop is up
        var name = Native.DesktopName(input) ?? "Default";
        if (_desktop != IntPtr.Zero && name == DesktopName)
        {
            Native.CloseDesktop(input);
            return;
        }
        if (Native.SetThreadDesktop(input))
        {
            if (_desktop != IntPtr.Zero) Native.CloseDesktop(_desktop);
            _desktop = input;
            if (name != DesktopName) Core.Log.Write($"[desktop] switched to {name}");
            DesktopName = name;
        }
        else
        {
            Native.CloseDesktop(input);
        }
    }

    public void Dispose() => _jobs.CompleteAdding();
}
