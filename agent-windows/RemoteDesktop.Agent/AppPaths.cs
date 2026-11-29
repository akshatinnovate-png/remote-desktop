using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

static class AppPaths
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteDesktop");
    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string StatusFile => Path.Combine(DataDir, "status.json");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteDesktop");
    public static string InstalledExe => Path.Combine(InstallDir, "RemoteDesktop.exe");

    // The data folder holds the PC's private key: only SYSTEM and administrators may read it.
    public static void EnsureDataDir()
    {
        var dir = Directory.CreateDirectory(DataDir);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }
        dir.SetAccessControl(sec);
        Directory.CreateDirectory(LogDir);
    }

    public static void UseFileLog(string name)
    {
        var path = Path.Combine(LogDir, name + ".log");
        var gate = new object();
        Log.Sink = line =>
        {
            lock (gate)
            {
                Directory.CreateDirectory(LogDir);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        };
    }
}

// Written by the agent so the setup window can show whether it is online.
sealed record StatusInfo(bool Online, string Message, int Sessions, DateTime Updated)
{
    public static void Write(AgentStatus s)
    {
        try
        {
            var tmp = AppPaths.StatusFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new StatusInfo(s.Online, s.Message, s.Sessions, DateTime.UtcNow)));
            File.Move(tmp, AppPaths.StatusFile, overwrite: true);
        }
        catch (IOException)
        {
        }
    }

    public static StatusInfo? Read()
    {
        try
        {
            return JsonSerializer.Deserialize<StatusInfo>(File.ReadAllText(AppPaths.StatusFile));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
