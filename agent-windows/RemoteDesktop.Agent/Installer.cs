using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

static class Installer
{
    public static bool IsInstalled() => ServiceController.GetServices().Any(s => s.ServiceName == AgentService.Name);

    public static ServiceControllerStatus? ServiceStatus()
    {
        try
        {
            using var sc = new ServiceController(AgentService.Name);
            return sc.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static void Install()
    {
        AppPaths.EnsureDataDir();
        StopService();

        // Copy this program to Program Files so the downloaded file can be deleted.
        var self = Environment.ProcessPath!;
        Directory.CreateDirectory(AppPaths.InstallDir);
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(AppPaths.InstalledExe), StringComparison.OrdinalIgnoreCase))
            CopyWithRetry(self, AppPaths.InstalledExe);

        var binPath = $"\"{AppPaths.InstalledExe}\" --service";
        if (IsInstalled()) Sc("config", AgentService.Name, "binPath=", binPath, "start=", "auto");
        else Sc("create", AgentService.Name, "binPath=", binPath, "start=", "auto", "obj=", "LocalSystem", "DisplayName=", "Remote Desktop Agent");
        Sc("description", AgentService.Name, "Lets you see and control this PC from your phone.");
        Sc("failure", AgentService.Name, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/30000");

        AllowSoftwareCtrlAltDel();
        EnableSecurityFeatures();
        CreateStartMenuShortcut();
        StartService();
        Log.Write("[setup] installed");
    }

    // The old service process may take a moment to release the file after stopping.
    static void CopyWithRetry(string from, string to)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(from, to, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(500);
            }
        }
    }

    public static void Uninstall()
    {
        StopService();
        if (IsInstalled()) Sc("delete", AgentService.Name);
        try
        {
            File.Delete(ShortcutPath);
        }
        catch (IOException)
        {
        }
        try
        {
            var self = Path.GetFullPath(Environment.ProcessPath!);
            if (!string.Equals(self, Path.GetFullPath(AppPaths.InstalledExe), StringComparison.OrdinalIgnoreCase) && File.Exists(AppPaths.InstalledExe))
            {
                File.Delete(AppPaths.InstalledExe);
                Directory.Delete(AppPaths.InstallDir);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        Log.Write("[setup] uninstalled");
    }

    public static void StartService()
    {
        using var sc = new ServiceController(AgentService.Name);
        if (sc.Status != ServiceControllerStatus.Running)
        {
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
        }
    }

    public static void StopService()
    {
        if (!IsInstalled()) return;
        using var sc = new ServiceController(AgentService.Name);
        if (sc.Status is ServiceControllerStatus.Stopped) return;
        if (sc.CanStop) sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
    }

    public static void RestartService()
    {
        StopService();
        StartService();
    }

    static string ShortcutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Remote Desktop.lnk");

    // Start menu entry for reopening this window later.
    static void CreateStartMenuShortcut()
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic link = shell.CreateShortcut(ShortcutPath);
            link.TargetPath = AppPaths.InstalledExe;
            link.WorkingDirectory = AppPaths.InstallDir;
            link.Description = "Remote Desktop settings";
            link.Save();
        }
        catch (Exception ex)
        {
            Log.Write($"[setup] could not create Start menu shortcut: {ex.Message}");
        }
    }

    // Windows only lets programs press Ctrl+Alt+Del if this policy is on (1 = services, 3 = services + accessibility apps).
    static void AllowSoftwareCtrlAltDel()
    {
        using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
        if (key.GetValue("SoftwareSASGeneration") is not int v || (v & 1) == 0) key.SetValue("SoftwareSASGeneration", 3, RegistryValueKind.DWord);
    }

    // Intruder photos and find-my-laptop need: Windows to record wrong sign-in passwords
    // (audit "Logon" failures, event 4625), and camera and location access for desktop apps.
    static void EnableSecurityFeatures()
    {
        try
        {
            // The Logon subcategory by GUID, so it works in every Windows language.
            Run("auditpol", "/set", "/subcategory:{0CCE9215-69AE-11D9-BED3-505054503030}", "/failure:enable");
        }
        catch (Exception ex)
        {
            Log.Write($"[setup] couldn't turn on sign-in auditing: {ex.Message}");
        }
        foreach (var cap in new[] { "webcam", "location" })
        {
            try
            {
                using var key = Registry.LocalMachine.CreateSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{cap}", writable: true);
                key.SetValue("Value", "Allow", RegistryValueKind.String);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                Log.Write($"[setup] couldn't allow {cap}: {ex.Message}");
            }
        }
    }

    // Stop the PC sleeping or hibernating while plugged in, including with the laptop lid closed.
    public static void KeepAwakeOnPower()
    {
        Run("powercfg", "/change", "standby-timeout-ac", "0");
        Run("powercfg", "/change", "hibernate-timeout-ac", "0");
        Run("powercfg", "/setacvalueindex", "SCHEME_CURRENT", "SUB_BUTTONS", "LIDACTION", "0");
        Run("powercfg", "/setactive", "SCHEME_CURRENT");
    }

    static void Sc(params string[] args) => Run("sc.exe", args);

    static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{file} {string.Join(' ', args)} failed: {output.Trim()}");
    }
}
