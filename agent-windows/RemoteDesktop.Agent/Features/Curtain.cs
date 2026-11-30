using System.Drawing;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// Privacy curtain: while the owner works remotely, the PC's own monitors show a plain
// cover (left out of screen capture, so the phone still sees the real screen) and the
// local keyboard and mouse are blocked. Ctrl+Alt+Del at the PC always lifts the block
// (a Windows rule). It switches off by itself when the phone disconnects.
sealed class Curtain(WindowsHost host)
{
    readonly object _lock = new();
    Thread? _thread;
    ApplicationContext? _context;
    string? _owner; // session that switched it on

    public bool On
    {
        get
        {
            lock (_lock) return _thread is not null;
        }
    }

    public void Show(ISessionSink session)
    {
        lock (_lock)
        {
            if (_thread is not null)
            {
                _owner = session.Id;
                return;
            }
            _owner = session.Id;
            var ready = new ManualResetEventSlim();
            _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "Curtain" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait(TimeSpan.FromSeconds(5));
        }
        // Input is blocked from the thread that injects the phone's input.
        host.OnDesktop(() => Native.BlockInput(true));
        session.Closed.Register(() =>
        {
            if (_owner == session.Id) Hide();
        });
        Log.Write("[curtain] on");
    }

    public void Hide()
    {
        ApplicationContext? ctx;
        lock (_lock)
        {
            ctx = _context;
            _context = null;
            _thread = null;
            _owner = null;
        }
        host.OnDesktop(() => Native.BlockInput(false));
        if (ctx?.MainForm is { } f)
        {
            try
            {
                f.BeginInvoke(() => ctx.ExitThread());
            }
            catch (InvalidOperationException)
            {
            }
        }
        Log.Write("[curtain] off");
    }

    void Run(ManualResetEventSlim ready)
    {
        try
        {
            // Windows must be made on the desktop that is showing.
            var input = Native.OpenInputDesktop(0, false, Native.DESKTOP_ALL);
            if (input != IntPtr.Zero) Native.SetThreadDesktop(input);
            var forms = new List<Form>();
            foreach (var screen in Screen.AllScreens)
            {
                var f = new CoverForm(screen.Bounds);
                forms.Add(f);
            }
            var main = forms[0];
            main.FormClosed += (_, _) =>
            {
                foreach (var f in forms.Skip(1)) f.Close();
            };
            _context = new ApplicationContext(main);
            foreach (var f in forms) f.Show();
            ready.Set();
            Application.Run(_context);
            foreach (var f in forms) f.Dispose();
        }
        catch (Exception ex)
        {
            Log.Write($"[curtain] {ex.Message}");
            ready.Set();
        }
    }

    sealed class CoverForm : Form
    {
        public CoverForm(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(0x1f, 0x1b, 0x1d);
            var label = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(0xf3, 0x87, 0x9f),
                Font = new Font(FontFamily.GenericMonospace, 18f),
                Text = "PC IN USE REMOTELY\n\nThe screen is hidden while its owner works on it from their phone.",
            };
            Controls.Add(label);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Leave this window out of screenshots, so the phone still sees what's underneath.
            Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020; // no-activate, tool window, click-through
                return cp;
            }
        }
    }
}
