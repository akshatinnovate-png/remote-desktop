using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// The Windows service (runs as LocalSystem in session 0, starts with Windows).
// Session 0 cannot see the screen, so the service starts a helper copy of this
// program ("--agent") inside the session that is on the monitor, still as SYSTEM,
// and restarts it whenever it exits or the active session changes.
// It also performs Ctrl+Alt+Del when the helper asks for it.
sealed class AgentService : ServiceBase
{
    public const string Name = "RemoteDesktopAgent";
    public const string SasEventName = @"Global\RemoteDesktopAgentSas";

    readonly CancellationTokenSource _stop = new();
    readonly AutoResetEvent _check = new(false);
    Process? _helper;
    uint _helperSession = uint.MaxValue;
    readonly Queue<DateTime> _recentStarts = new();

    public AgentService()
    {
        ServiceName = Name;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        Log.Write("[service] starting");
        new Thread(MonitorLoop) { IsBackground = true, Name = "Monitor" }.Start();
        new Thread(SasLoop) { IsBackground = true, Name = "SAS" }.Start();
    }

    protected override void OnStop()
    {
        Log.Write("[service] stopping");
        _stop.Cancel();
        _check.Set();
        KillHelper();
    }

    protected override void OnShutdown() => OnStop();

    protected override void OnSessionChange(SessionChangeDescription change) => _check.Set();

    void MonitorLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                EnsureHelper();
            }
            catch (Exception ex)
            {
                Log.Write($"[service] {ex.Message}");
            }
            _check.WaitOne(TimeSpan.FromSeconds(2));
        }
    }

    void EnsureHelper()
    {
        var session = Native.WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF) return; // no console session (switching users)
        if (_helper is { HasExited: false } && _helperSession == session) return;

        if (_helper is not null)
        {
            // ExitCode isn't readable for a process this object didn't start: just say it exited.
            Log.Write(_helper.HasExited ? "[service] helper exited; starting it again" : $"[service] console session changed to {session}");
            KillHelper();
        }

        // Back off if the helper keeps dying (e.g. no password or server set yet).
        while (_recentStarts.Count > 0 && DateTime.UtcNow - _recentStarts.Peek() > TimeSpan.FromMinutes(2)) _recentStarts.Dequeue();
        if (_recentStarts.Count >= 5)
        {
            _check.WaitOne(TimeSpan.FromSeconds(30));
            if (_stop.IsCancellationRequested) return;
        }
        _recentStarts.Enqueue(DateTime.UtcNow);

        _helper = LaunchInSession(session, "--agent");
        _helperSession = session;
        Log.Write($"[service] helper started in session {session} (pid {_helper.Id})");
    }

    void KillHelper()
    {
        try
        {
            if (_helper is { HasExited: false }) _helper.Kill();
        }
        catch (Exception ex)
        {
            Log.Write($"[service] could not stop helper: {ex.Message}");
        }
        _helper?.Dispose();
        _helper = null;
    }

    static Process LaunchInSession(uint session, string args)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path");
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_ALL_ACCESS, out var token))
            throw new InvalidOperationException($"OpenProcessToken failed ({Marshal.GetLastWin32Error()})");
        IntPtr dup = IntPtr.Zero;
        try
        {
            if (!Native.DuplicateTokenEx(token, Native.TOKEN_ALL_ACCESS, IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary, out dup))
                throw new InvalidOperationException($"DuplicateTokenEx failed ({Marshal.GetLastWin32Error()})");
            if (!Native.SetTokenInformation(dup, Native.TokenSessionId, ref session, sizeof(uint)))
                throw new InvalidOperationException($"SetTokenInformation failed ({Marshal.GetLastWin32Error()})");
            var si = new Native.STARTUPINFO { cb = Marshal.SizeOf<Native.STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            if (!Native.CreateProcessAsUser(dup, exe, $"\"{exe}\" {args}", IntPtr.Zero, IntPtr.Zero, false,
                    Native.CREATE_NO_WINDOW | Native.CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out var pi))
                throw new InvalidOperationException($"CreateProcessAsUser failed ({Marshal.GetLastWin32Error()})");
            Native.CloseHandle(pi.hThread);
            Native.CloseHandle(pi.hProcess);
            return Process.GetProcessById(pi.dwProcessId);
        }
        finally
        {
            if (dup != IntPtr.Zero) Native.CloseHandle(dup);
            Native.CloseHandle(token);
        }
    }

    void SasLoop()
    {
        using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, SasEventName);
        var handles = new[] { ev, _stop.Token.WaitHandle };
        while (WaitHandle.WaitAny(handles) == 0)
        {
            try
            {
                Native.SendSAS(false);
                Log.Write("[service] sent Ctrl+Alt+Del");
            }
            catch (Exception ex)
            {
                Log.Write($"[service] Ctrl+Alt+Del failed: {ex.Message}");
            }
        }
    }

    // Called from the helper process.
    public static bool RequestSas()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(SasEventName);
            return ev.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
