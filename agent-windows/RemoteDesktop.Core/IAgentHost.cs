using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

public sealed record ScreenInfo(int W, int H, bool Primary, string Name);

// One changed area of the screen image, as a JPEG.
public sealed record FrameRect(int X, int Y, int W, int H, byte[] Jpeg);

// A screen update: the rectangles that changed inside a StreamW x StreamH image.
public sealed record CapturedFrame(int StreamW, int StreamH, IReadOnlyList<FrameRect> Rects);

// Platform side of the agent: what is on screen, and how to act on it.
// Methods may be called from any thread; implementations marshal as needed.
public interface IAgentHost
{
    string Name { get; }
    IReadOnlyList<ScreenInfo> Screens();

    // "normal", "locked", "login" or "secure" (see docs/PROTOCOL.md).
    string DesktopState();

    // Returns null when nothing changed since the last capture (unless force).
    Task<CapturedFrame?> CaptureAsync(int screen, int maxW, double quality, bool force, CancellationToken ct);

    // How long to wait before the next capture attempt.
    int FrameDelayMs(bool lastChanged);

    void Mouse(string kind, double x, double y, int button, int screen);
    void Wheel(double dx, double dy);
    void Key(string key, IReadOnlyList<string> mods);
    void Text(string text);
    void SecureAttention();

    // ---------- PC dashboard ----------

    // lock, sleep, restart, shutdown, vol-up, vol-down, mute, play-pause, next, prev, alarm-start, alarm-stop.
    // Throws (with a user-readable message) if the action failed or is unknown.
    Task RunActionAsync(string name);

    // battery, cpu, memory, disks, uptime, user, os, volume (see docs/PROTOCOL.md).
    Task<JsonObject> SystemInfoAsync();

    // Apps with a window in the on-screen session: [{ pid, name, title, mem }].
    JsonArray RunningApps();

    void CloseApp(int pid);

    Task<string> GetClipboardAsync();
    Task SetClipboardAsync(string text);

    // Where uploads from the phone go (the signed-in user's Downloads folder).
    string UploadFolder();

    // Folders searched first (user folders), then the rest (drives).
    IReadOnlyList<string> SearchRoots();

    // Extra abilities (terminal, camera, agent mode, ...), or null if the platform has none.
    IFeatureHost? Features => null;
}

public static class Log
{
    public static Action<string> Sink { get; set; } = Console.WriteLine;

    public static void Write(string message)
    {
        try
        {
            Sink($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");
        }
        catch
        {
            // logging must never break the agent
        }
    }
}
