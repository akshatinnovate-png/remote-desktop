using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// One executable, four modes:
//   (no arguments)  setup window (asks for administrator rights)
//   --service       the Windows service (started by Windows)
//   --agent         the helper the service runs in the on-screen session
//   --console       run the agent in this window, for testing without installing
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var mode = args.FirstOrDefault() ?? "";
        try
        {
            switch (mode)
            {
                case "--service":
                    AppPaths.UseFileLog("service");
                    ServiceBase.Run(new AgentService());
                    return 0;
                case "--agent":
                    AppPaths.UseFileLog("agent");
                    return RunAgent(viaService: true);
                case "--support":
                    // Help-a-friend without installing or admin rights.
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    Application.EnableVisualStyles();
                    Application.Run(new QuickSupportForm(""));
                    return 0;
                case "--console":
                    if (!IsAdmin()) return RelaunchAsAdmin(args); // the config folder is admin-only
                    Native.AllocConsole();
                    Log.Sink = Console.WriteLine;
                    return RunAgent(viaService: false);
                default:
                    if (!IsAdmin()) return RelaunchAsAdmin(args);
                    AppPaths.UseFileLog("setup");
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new SetupForm());
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[fatal] {ex}");
            if (mode == "") MessageBox.Show(ex.Message, "Remote Desktop", MessageBoxButtons.OK, MessageBoxIcon.Error);
            if (mode == "--console")
            {
                Console.WriteLine("Press Enter to close.");
                Console.ReadLine();
            }
            return 1;
        }
    }

    static int RunAgent(bool viaService)
    {
        // A crash anywhere should leave a trace in the log (the service then restarts us).
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"[fatal] {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write($"[agent] background task failed: {e.Exception.GetBaseException()}");
            e.SetObserved();
        };
        // Errors in the agent's small windows (curtain, phone notifications) are logged, not fatal.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write($"[agent] window error: {e.Exception}");
        // Only one agent at a time.
        using var mutex = new Mutex(false, @"Global\RemoteDesktopAgentHelper");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15)))
            {
                Log.Write("[agent] another agent is already running");
                return 3;
            }
        }
        catch (AbandonedMutexException)
        {
            // previous agent was killed; we own the mutex now
        }

        var config = AgentConfig.Load(AppPaths.ConfigFile);
        if (config is null || !config.HasPassword || string.IsNullOrWhiteSpace(config.ServerUrl))
        {
            const string msg = "Not set up yet: open the Remote Desktop app and set a password and server address.";
            Log.Write($"[agent] {msg}");
            StatusInfo.Write(new AgentStatus(false, msg, 0));
            if (!viaService) Console.ReadLine();
            return 2;
        }

        using var host = new WindowsHost(viaService ? AgentService.RequestSas : TrySasDirect);
        var client = new AgentClient(config, host, new FileService(), AppPaths.DataDir, StatusInfo.Write);
        using var features = new Features.WindowsFeatures(host, AppPaths.DataDir) { Client = client };
        using var phones = new Features.PhoneHub(features, config);
        features.Phones = phones;
        host.Features = features;
        client.Activity = features.Activity.Add;
        client.NativeAlert = (title, body, photo, about) => _ = phones.AlertAsync(title, body, photo, about);
        features.Start();
        phones.Start();
        Log.Write($"[agent] starting. Code {Protocol.FormatCode(config.Code)}, fingerprint {client.Fingerprint}, server {client.WsUrl}");
        if (!viaService)
        {
            Console.WriteLine();
            Console.WriteLine($"  Code:        {Protocol.FormatCode(config.Code)}");
            Console.WriteLine($"  Fingerprint: {client.Fingerprint}");
            Console.WriteLine("  Test mode: works while you are signed in. Install the service for the lock screen.");
            Console.WriteLine("  Close this window to stop.");
            Console.WriteLine();
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        client.RunAsync(cts.Token).GetAwaiter().GetResult();
        return 0;
    }

    static bool TrySasDirect()
    {
        try
        {
            Native.SendSAS(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static int RelaunchAsAdmin(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No admin rights: someone may just want help from a friend.
            var answer = MessageBox.Show("Remote Desktop needs administrator rights to install.\n\nWithout them you can still let a friend help you once from their phone. Do that now?", "Remote Desktop", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer == DialogResult.Yes)
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.Run(new QuickSupportForm(""));
            }
        }
        return 0;
    }
}
