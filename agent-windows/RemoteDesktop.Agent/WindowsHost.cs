using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent;

// The real PC: GDI screen capture, SendInput for mouse/keyboard, SendSAS for Ctrl+Alt+Del.
sealed partial class WindowsHost : IAgentHost, IDisposable
{
    readonly DesktopThread _desk = new();
    readonly Func<bool> _requestSas;
    readonly ImageCodecInfo _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    // Capture buffers, reused between frames (only touched on the desktop thread).
    Bitmap? _full;
    Bitmap? _scaled;
    byte[]? _lastPixels;
    byte[]? _pixels;
    int _lastW;
    int _lastH;
    bool _needsSharpFrame; // a lower-quality "in motion" picture was sent; send a sharp one once things settle
    double _wheelX;
    double _wheelY;

    sealed record Monitor(Native.RECT Rect, bool Primary, string Device);

    public WindowsHost(Func<bool> requestSas)
    {
        _requestSas = requestSas;
    }

    public string Name => Environment.MachineName;

    // Terminal, camera, agent mode and the other extras (set up by Program).
    public IFeatureHost? Features { get; set; }

    // ---------- screens ----------

    List<Monitor> Monitors()
    {
        var list = new List<Monitor>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var info = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(h, ref info))
                list.Add(new Monitor(info.rcMonitor, (info.dwFlags & Native.MONITORINFOF_PRIMARY) != 0, info.szDevice));
            return true;
        }, IntPtr.Zero);
        if (list.Count == 0)
        {
            // Fallback: whole virtual screen.
            var r = new Native.RECT
            {
                Left = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN),
                Top = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
            };
            r.Right = r.Left + Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN);
            r.Bottom = r.Top + Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN);
            list.Add(new Monitor(r, true, "Screen"));
        }
        return list;
    }

    public IReadOnlyList<ScreenInfo> Screens() =>
        _desk.Invoke(() => Monitors().Select((m, i) => new ScreenInfo(m.Rect.Width, m.Rect.Height, m.Primary, $"Monitor {i + 1}")).ToList())
            .GetAwaiter().GetResult();

    Native.RECT MonitorRect(int screen)
    {
        var mons = Monitors();
        return mons[Math.Clamp(screen, 0, mons.Count - 1)].Rect;
    }

    public string DesktopState()
    {
        if (!string.Equals(_desk.DesktopName, "Winlogon", StringComparison.OrdinalIgnoreCase)) return "normal";
        var session = Native.WTSGetActiveConsoleSessionId();
        if (string.IsNullOrEmpty(SessionUser(session))) return "login";
        return SessionLocked(session) ? "locked" : "secure";
    }

    static string? SessionUser(uint session)
    {
        if (!Native.WTSQuerySessionInformation(IntPtr.Zero, session, Native.WTSUserName, out var buf, out _)) return null;
        try
        {
            return Marshal.PtrToStringUni(buf);
        }
        finally
        {
            Native.WTSFreeMemory(buf);
        }
    }

    static bool SessionLocked(uint session)
    {
        if (!Native.WTSQuerySessionInformation(IntPtr.Zero, session, Native.WTSSessionInfoEx, out var buf, out var bytes)) return true;
        try
        {
            // WTSINFOEX: DWORD Level, then (8-byte aligned) SessionId, SessionState, SessionFlags.
            if (bytes < 20) return true;
            var flags = Marshal.ReadInt32(buf, 16);
            return flags == 0; // WTS_SESSIONSTATE_LOCK
        }
        finally
        {
            Native.WTSFreeMemory(buf);
        }
    }

    // ---------- capture ----------

    public Task<CapturedFrame?> CaptureAsync(int screen, int maxW, double quality, bool force, CancellationToken ct) =>
        _desk.Invoke(() => Capture(screen, maxW, quality, force));

    public int FrameDelayMs(bool lastChanged) => lastChanged ? 30 : 120;

    // Game mode: the whole (scaled) screen as BGRA pixels, width a multiple of 16 and height even.
    Bitmap? _gFull;
    Bitmap? _gScaled;

    public Task<(byte[] Px, int W, int H)?> CaptureRawAsync(int screen, int maxW, byte[]? reuse) => _desk.Invoke<(byte[], int, int)?>(() =>
    {
        var r = MonitorRect(screen);
        int w = r.Width, h = r.Height;
        if (w <= 16 || h <= 16) return null;
        if (_gFull is null || _gFull.Width != w || _gFull.Height != h)
        {
            _gFull?.Dispose();
            _gFull = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        }
        using (var g = Graphics.FromImage(_gFull))
        {
            var dst = g.GetHdc();
            var src = Native.GetDC(IntPtr.Zero);
            try
            {
                Native.BitBlt(dst, 0, 0, w, h, src, r.Left, r.Top, Native.SRCCOPY | Native.CAPTUREBLT);
                DrawCursor(dst, r);
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, src);
                g.ReleaseHdc(dst);
            }
        }
        var sw = Math.Min(w, Math.Max(320, maxW)) / 16 * 16;
        var sh = Math.Max(2, (int)Math.Round(h * (double)sw / w) / 2 * 2);
        if (_gScaled is null || _gScaled.Width != sw || _gScaled.Height != sh)
        {
            _gScaled?.Dispose();
            _gScaled = new Bitmap(sw, sh, PixelFormat.Format32bppRgb);
        }
        using (var g = Graphics.FromImage(_gScaled))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(_gFull, new Rectangle(0, 0, sw, sh));
        }
        var px = reuse is not null && reuse.Length == sw * sh * 4 ? reuse : new byte[sw * sh * 4];
        var data = _gScaled.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < sh; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * sw * 4, sw * 4);
        }
        finally
        {
            _gScaled.UnlockBits(data);
        }
        return (px, sw, sh);
    });

    CapturedFrame? Capture(int screen, int maxW, double quality, bool force)
    {
        var r = MonitorRect(screen);
        int w = r.Width, h = r.Height;
        if (w <= 0 || h <= 0) return null;

        if (_full is null || _full.Width != w || _full.Height != h)
        {
            _full?.Dispose();
            _full = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        }
        using (var g = Graphics.FromImage(_full))
        {
            var dst = g.GetHdc();
            var src = Native.GetDC(IntPtr.Zero);
            try
            {
                Native.BitBlt(dst, 0, 0, w, h, src, r.Left, r.Top, Native.SRCCOPY | Native.CAPTUREBLT);
                DrawCursor(dst, r);
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, src);
                g.ReleaseHdc(dst);
            }
        }

        var sw = Math.Min(w, maxW);
        var sh = Math.Max(1, (int)Math.Round(h * (double)sw / w));
        Bitmap frame = _full;
        if (sw != w)
        {
            if (_scaled is null || _scaled.Width != sw || _scaled.Height != sh)
            {
                _scaled?.Dispose();
                _scaled = new Bitmap(sw, sh, PixelFormat.Format32bppRgb);
            }
            using var g = Graphics.FromImage(_scaled);
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(_full, new Rectangle(0, 0, sw, sh));
            frame = _scaled;
        }

        // Copy the pixels out and work out which parts changed since the last capture.
        var data = frame.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int stride;
        try
        {
            stride = Math.Abs(data.Stride);
            var len = stride * sh;
            if (_pixels is null || _pixels.Length != len) _pixels = new byte[len];
            Marshal.Copy(data.Scan0, _pixels, 0, len);
        }
        finally
        {
            frame.UnlockBits(data);
        }

        var full = new TileDiff.Rect(0, 0, sw, sh);
        List<TileDiff.Rect> rects;
        var inMotion = false;
        if (force || _lastPixels is null || _lastPixels.Length != _pixels.Length || _lastW != sw || _lastH != sh)
        {
            rects = [full];
        }
        else
        {
            rects = TileDiff.Find(_lastPixels, _pixels, sw, sh, stride);
            long area = rects.Sum(rc => (long)rc.W * rc.H);
            // Big changes (scrolling, dragging windows, video) are sent at lower quality so they
            // arrive faster; a sharp picture follows as soon as the screen stops changing.
            inMotion = area > (long)sw * sh / 4;
            // Many scattered changes: one whole image is smaller and faster.
            if (rects.Count > 24 || area > (long)sw * sh * 6 / 10) rects = [full];
        }
        (_lastPixels, _pixels) = (_pixels, _lastPixels);
        _lastW = sw;
        _lastH = sh;
        if (rects.Count == 0)
        {
            if (!_needsSharpFrame) return null;
            rects = [full]; // settle: replace the blurry in-motion picture with a sharp one
        }
        _needsSharpFrame = inMotion;
        var q = inMotion ? Math.Max(0.25, quality * 0.6) : quality;

        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Round(q * 100));
        var parts = new List<FrameRect>(rects.Count);
        foreach (var rc in rects)
        {
            using var ms = new MemoryStream();
            if (rc == full)
            {
                frame.Save(ms, _jpegCodec, ep);
            }
            else
            {
                using var piece = frame.Clone(new Rectangle(rc.X, rc.Y, rc.W, rc.H), PixelFormat.Format32bppRgb);
                piece.Save(ms, _jpegCodec, ep);
            }
            parts.Add(new FrameRect(rc.X, rc.Y, rc.W, rc.H, ms.ToArray()));
        }
        return new CapturedFrame(sw, sh, parts);
    }

    static void DrawCursor(IntPtr hdc, Native.RECT monitor)
    {
        var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci) || (ci.flags & Native.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;
        int hx = 0, hy = 0;
        if (Native.GetIconInfo(ci.hCursor, out var ii))
        {
            hx = ii.xHotspot;
            hy = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }
        Native.DrawIconEx(hdc, ci.ptScreenPos.X - monitor.Left - hx, ci.ptScreenPos.Y - monitor.Top - hy, ci.hCursor, 0, 0, 0, IntPtr.Zero, Native.DI_NORMAL);
    }

    // ---------- mouse ----------

    public void Mouse(string kind, double x, double y, int button, int screen) => _desk.Post(() =>
    {
        var r = MonitorRect(screen);
        var px = r.Left + x * (r.Width - 1);
        var py = r.Top + y * (r.Height - 1);
        var vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        var vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        var vw = Math.Max(2, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(2, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
        var nx = (int)Math.Round((px - vx) * 65535.0 / (vw - 1));
        var ny = (int)Math.Round((py - vy) * 65535.0 / (vh - 1));

        // Honour "swap primary and secondary buttons" so a tap is always a primary click.
        if (Native.GetSystemMetrics(Native.SM_SWAPBUTTON) != 0 && button != 1) button = 2 - button;
        uint flags = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK;
        flags |= (kind, button) switch
        {
            ("down", 0) => Native.MOUSEEVENTF_LEFTDOWN,
            ("up", 0) => Native.MOUSEEVENTF_LEFTUP,
            ("down", 1) => Native.MOUSEEVENTF_MIDDLEDOWN,
            ("up", 1) => Native.MOUSEEVENTF_MIDDLEUP,
            ("down", 2) => Native.MOUSEEVENTF_RIGHTDOWN,
            ("up", 2) => Native.MOUSEEVENTF_RIGHTUP,
            _ => 0u,
        };
        Send([MouseInput(nx, ny, 0, flags)]);
    });

    public void Wheel(double dx, double dy) => _desk.Post(() =>
    {
        // Phone sends CSS pixels; ~40 px per wheel notch (120 units). Positive dy = scroll down.
        _wheelY += -dy * 120 / 40;
        _wheelX += dx * 120 / 40;
        var inputs = new List<Native.INPUT>();
        var iy = (int)_wheelY;
        var ix = (int)_wheelX;
        if (iy != 0)
        {
            inputs.Add(MouseInput(0, 0, unchecked((uint)iy), Native.MOUSEEVENTF_WHEEL));
            _wheelY -= iy;
        }
        if (ix != 0)
        {
            inputs.Add(MouseInput(0, 0, unchecked((uint)ix), Native.MOUSEEVENTF_HWHEEL));
            _wheelX -= ix;
        }
        if (inputs.Count > 0) Send(inputs.ToArray());
    });

    static Native.INPUT MouseInput(int x, int y, uint data, uint flags) => new()
    {
        type = Native.INPUT_MOUSE,
        U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dx = x, dy = y, mouseData = data, dwFlags = flags } },
    };

    // ---------- keyboard ----------

    const ushort VK_SHIFT = 0xA0, VK_CONTROL = 0xA2, VK_MENU = 0xA4, VK_LWIN = 0x5B, VK_CAPITAL = 0x14;

    static readonly Dictionary<string, (ushort Vk, bool Ext)> NamedKeys = new(StringComparer.Ordinal)
    {
        ["Enter"] = (0x0D, false),
        ["Backspace"] = (0x08, false),
        ["Tab"] = (0x09, false),
        ["Escape"] = (0x1B, false),
        ["Delete"] = (0x2E, true),
        ["Insert"] = (0x2D, true),
        ["Home"] = (0x24, true),
        ["End"] = (0x23, true),
        ["PageUp"] = (0x21, true),
        ["PageDown"] = (0x22, true),
        ["ArrowLeft"] = (0x25, true),
        ["ArrowUp"] = (0x26, true),
        ["ArrowRight"] = (0x27, true),
        ["ArrowDown"] = (0x28, true),
        ["PrintScreen"] = (0x2C, true),
        ["CapsLock"] = (0x14, false),
        ["ContextMenu"] = (0x5D, true),
        ["Meta"] = (0x5B, true),
        [" "] = (0x20, false),
        ["F1"] = (0x70, false), ["F2"] = (0x71, false), ["F3"] = (0x72, false), ["F4"] = (0x73, false),
        ["F5"] = (0x74, false), ["F6"] = (0x75, false), ["F7"] = (0x76, false), ["F8"] = (0x77, false),
        ["F9"] = (0x78, false), ["F10"] = (0x79, false), ["F11"] = (0x7A, false), ["F12"] = (0x7B, false),
    };

    public void Key(string key, IReadOnlyList<string> mods) => _desk.Post(() =>
    {
        ushort vk;
        bool ext;
        if (NamedKeys.TryGetValue(key, out var named))
        {
            (vk, ext) = named;
        }
        else if (key.Length == 1)
        {
            var scan = Native.VkKeyScanEx(key[0], KeyboardLayout());
            if (scan == -1) return;
            vk = (ushort)(scan & 0xFF);
            ext = false;
        }
        else
        {
            return;
        }

        var modVks = new List<(ushort, bool)>();
        if (mods.Contains("ctrl")) modVks.Add((VK_CONTROL, false));
        if (mods.Contains("alt")) modVks.Add((VK_MENU, false));
        if (mods.Contains("shift")) modVks.Add((VK_SHIFT, false));
        if (mods.Contains("win")) modVks.Add((VK_LWIN, true));
        Send(Chord(modVks, vk, ext));
    });

    // Holds or releases one key (game controls). Keys held when a session ends are released by ReleaseHeld.
    readonly HashSet<(ushort, bool)> _held = [];

    public void KeyState(string key, bool down) => _desk.Post(() =>
    {
        ushort vk;
        bool ext;
        if (key is "ctrl" or "alt" or "shift" or "win")
            (vk, ext) = key switch { "ctrl" => (VK_CONTROL, false), "alt" => (VK_MENU, false), "shift" => (VK_SHIFT, false), _ => (VK_LWIN, true) };
        else if (NamedKeys.TryGetValue(key, out var named))
            (vk, ext) = named;
        else if (key.Length == 1 && Native.VkKeyScanEx(key[0], KeyboardLayout()) is var scan && scan != -1)
            (vk, ext) = ((ushort)(scan & 0xFF), false);
        else
            return;
        if (down ? !_held.Add((vk, ext)) : !_held.Remove((vk, ext))) return;
        Send([VkInput(vk, ext, !down)]);
    });

    public void ReleaseHeld() => _desk.Post(() =>
    {
        foreach (var (vk, ext) in _held) Send([VkInput(vk, ext, true)]);
        _held.Clear();
    });

    // Runs on the thread that is attached to the on-screen desktop (needed for windows, input and UI Automation).
    public Task<T> OnDesktop<T>(Func<T> fn) => _desk.Invoke(fn);

    public void Text(string text) => _desk.Post(() =>
    {
        var layout = KeyboardLayout();
        var capsOn = (Native.GetKeyState(VK_CAPITAL) & 1) != 0;
        var inputs = new List<Native.INPUT>();
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r') continue;
            if (c == '\n')
            {
                inputs.AddRange(Chord([], 0x0D, false));
                continue;
            }
            // Prefer real key presses (they work everywhere, including the sign-in
            // screen); fall back to Unicode input for characters not on the keyboard.
            var scan = char.IsSurrogate(c) ? (short)-1 : Native.VkKeyScanEx(c, layout);
            var shiftState = scan == -1 ? 0xFF : (scan >> 8) & 0xFF;
            if (scan != -1 && (shiftState & ~1) == 0)
            {
                var needShift = (shiftState & 1) != 0;
                if (capsOn && char.IsLetter(c)) needShift = !needShift;
                inputs.AddRange(Chord(needShift ? [(VK_SHIFT, false)] : [], (ushort)(scan & 0xFF), false));
            }
            else
            {
                inputs.Add(KeyInput(0, c, Native.KEYEVENTF_UNICODE));
                inputs.Add(KeyInput(0, c, Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP));
            }
        }
        if (inputs.Count > 0) Send(inputs.ToArray());
    });

    static Native.INPUT[] Chord(List<(ushort Vk, bool Ext)> mods, ushort vk, bool ext)
    {
        var list = new List<Native.INPUT>();
        foreach (var (m, e) in mods) list.Add(VkInput(m, e, false));
        list.Add(VkInput(vk, ext, false));
        list.Add(VkInput(vk, ext, true));
        for (int i = mods.Count - 1; i >= 0; i--) list.Add(VkInput(mods[i].Vk, mods[i].Ext, true));
        return list.ToArray();
    }

    static Native.INPUT VkInput(ushort vk, bool ext, bool up)
    {
        var scan = (ushort)Native.MapVirtualKey(vk, 0);
        uint flags = (ext ? Native.KEYEVENTF_EXTENDEDKEY : 0) | (up ? Native.KEYEVENTF_KEYUP : 0);
        return KeyInput(vk, scan, flags);
    }

    static Native.INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = Native.INPUT_KEYBOARD,
        U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
    };

    static IntPtr KeyboardLayout()
    {
        var fg = Native.GetForegroundWindow();
        var thread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, IntPtr.Zero);
        return Native.GetKeyboardLayout(thread);
    }

    static void Send(Native.INPUT[] inputs)
    {
        var sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        if (sent != inputs.Length) Log.Write($"[input] SendInput sent {sent}/{inputs.Length} (error {Marshal.GetLastWin32Error()})");
    }

    // ---------- Ctrl+Alt+Del ----------

    public void SecureAttention()
    {
        if (!_requestSas()) Log.Write("[input] Ctrl+Alt+Del is only available when running as the installed service");
    }

    public void Dispose()
    {
        _desk.Dispose();
        _full?.Dispose();
        _scaled?.Dispose();
    }
}
