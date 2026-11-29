namespace RemoteDesktop.Core;

public sealed record ScreenInfo(int W, int H, bool Primary, string Name);

public sealed record CapturedFrame(int StreamW, int StreamH, byte[] Jpeg);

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
