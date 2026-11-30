using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Starts programs as the person signed in at the PC (not as SYSTEM, which the agent runs as),
// so browsers, documents and terminal commands run with their account and files.
static class RunAs
{
    // A process started for the user, with its output when requested.
    public sealed class Started(Process process, Stream? output, Stream? input) : IDisposable
    {
        public Process Process { get; } = process;
        public Stream? Output { get; } = output; // stdout and stderr together
        public Stream? Input { get; } = input;

        public void Dispose()
        {
            Output?.Dispose();
            Input?.Dispose();
            Process.Dispose();
        }
    }

    public static bool UserSignedIn => UserToken() is var t && t != IntPtr.Zero && Close(t);

    static bool Close(IntPtr h)
    {
        Native.CloseHandle(h);
        return true;
    }

    static IntPtr UserToken()
    {
        var session = Native.WTSGetActiveConsoleSessionId();
        return Native.WTSQueryUserToken(session, out var token) ? token : IntPtr.Zero;
    }

    // asAdmin: run as SYSTEM in the user's session instead (full rights; terminal only, on request).
    public static Started Start(string commandLine, string? cwd = null, bool capture = false, bool hidden = true, bool asAdmin = false)
    {
        IntPtr token;
        if (asAdmin)
        {
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_ALL_ACCESS, out var self))
                throw new FeatureException("Couldn't get administrator rights.");
            if (!Native.DuplicateTokenEx(self, Native.TOKEN_ALL_ACCESS, IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary, out token))
            {
                Native.CloseHandle(self);
                throw new FeatureException("Couldn't get administrator rights.");
            }
            Native.CloseHandle(self);
        }
        else
        {
            token = UserToken();
            if (token == IntPtr.Zero)
            {
                // Not running as a service (test mode): start it as ourselves.
                if (!Environment.UserName.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)) return StartDirect(commandLine, cwd, capture, hidden);
                throw new FeatureException("Nobody is signed in on the PC. Sign in first (you can do that from the Screen tab).");
            }
        }

        IntPtr env = IntPtr.Zero;
        IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero, inRead = IntPtr.Zero, inWrite = IntPtr.Zero;
        try
        {
            if (!asAdmin) Native.CreateEnvironmentBlock(out env, token, false);
            var si = new Native.STARTUPINFO
            {
                cb = Marshal.SizeOf<Native.STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = hidden ? Native.STARTF_USESHOWWINDOW : 0,
                wShowWindow = (short)(hidden ? 0 : 1),
            };
            var inherit = false;
            if (capture)
            {
                var sa = new Native.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Native.SECURITY_ATTRIBUTES>(), bInheritHandle = true };
                if (!Native.CreatePipe(out outRead, out outWrite, ref sa, 0) || !Native.CreatePipe(out inRead, out inWrite, ref sa, 0))
                    throw new FeatureException("Couldn't start the program (pipe).");
                Native.SetHandleInformation(outRead, Native.HANDLE_FLAG_INHERIT, 0);
                Native.SetHandleInformation(inWrite, Native.HANDLE_FLAG_INHERIT, 0);
                si.dwFlags |= Native.STARTF_USESTDHANDLES;
                si.hStdOutput = outWrite;
                si.hStdError = outWrite;
                si.hStdInput = inRead;
                inherit = true;
            }
            var flags = Native.CREATE_UNICODE_ENVIRONMENT | (capture ? Native.CREATE_NO_WINDOW : 0);
            if (!Native.CreateProcessAsUser(token, null, commandLine, IntPtr.Zero, IntPtr.Zero, inherit, flags, env, cwd, ref si, out var pi))
                throw new FeatureException($"Couldn't start the program (error {Marshal.GetLastWin32Error()}).");
            Native.CloseHandle(pi.hThread);
            Native.CloseHandle(pi.hProcess);
            var process = Process.GetProcessById(pi.dwProcessId);
            Stream? output = null, input = null;
            if (capture)
            {
                Native.CloseHandle(outWrite);
                Native.CloseHandle(inRead);
                outWrite = inRead = IntPtr.Zero;
                output = new FileStream(new SafeFileHandle(outRead, true), FileAccess.Read, 4096, false);
                input = new FileStream(new SafeFileHandle(inWrite, true), FileAccess.Write, 4096, false);
                outRead = inWrite = IntPtr.Zero;
            }
            return new Started(process, output, input);
        }
        finally
        {
            foreach (var h in new[] { outRead, outWrite, inRead, inWrite })
                if (h != IntPtr.Zero) Native.CloseHandle(h);
            if (env != IntPtr.Zero) Native.DestroyEnvironmentBlock(env);
            Native.CloseHandle(token);
        }
    }

    static Started StartDirect(string commandLine, string? cwd, bool capture, bool hidden)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/d /s /c \"{commandLine}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = hidden || capture,
            WorkingDirectory = cwd ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            RedirectStandardOutput = capture,
            RedirectStandardError = false,
            RedirectStandardInput = capture,
        };
        var p = Process.Start(psi) ?? throw new FeatureException("Couldn't start the program.");
        return new Started(p, capture ? p.StandardOutput.BaseStream : null, capture ? p.StandardInput.BaseStream : null);
    }

    // Opens a web address, file or folder the way double-clicking it would, as the signed-in user.
    public static void Open(string target)
    {
        using var _ = Start($"explorer.exe \"{target.Replace("\"", "")}\"", hidden: false);
    }

    public static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    // PowerShell one-liner, run hidden as the user. Returns when it has finished (or after the timeout).
    public static async Task<string> PowerShellAsync(string script, TimeSpan timeout, bool asAdmin = false)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        using var p = Start($"powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", capture: true, asAdmin: asAdmin);
        p.Input?.Close();
        using var reader = new StreamReader(p.Output!);
        var read = reader.ReadToEndAsync();
        var done = await Task.WhenAny(read, Task.Delay(timeout));
        if (done != read)
        {
            try
            {
                p.Process.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }
            return "";
        }
        return await read;
    }
}
