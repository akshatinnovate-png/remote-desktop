using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

// A feature request failed; Message is shown to the user as is.
public sealed class FeatureException(string message) : Exception(message);

// One phone connection, as seen by a feature: lets it push messages (terminal output,
// camera pictures, agent steps) and tells it when the phone has gone.
public interface ISessionSink
{
    string Id { get; }
    // Cancelled when the phone disconnects: stop streams and undo session-only state (e.g. the privacy curtain).
    CancellationToken Closed { get; }
    Task SendJsonAsync(JsonObject msg);
    // Binary media: channel (MediaCamera, MediaVideo), sequence number, flags (MediaKey), payload.
    Task SendMediaAsync(byte channel, uint seq, byte flags, ReadOnlyMemory<byte> payload);
    // Asks the phone a yes/no question (risky agent steps). False if it disconnects.
    Task<bool> ConfirmAsync(string title, string detail);
}

// Extra abilities of the platform (the Windows app implements them; tests use a fake).
// The phone sends { t: "x", rid, op, args } and gets { t: "x", rid, ok, ...reply }.
// Only the owner can call these; guests never can.
public interface IFeatureHost
{
    // Operation names this PC supports, sent to the phone in "welcome".
    IReadOnlyCollection<string> Ops { get; }

    // Returns the reply fields, or throws FeatureException with a message for the user.
    Task<JsonObject> CallAsync(string op, JsonObject args, ISessionSink session, CancellationToken ct);

    // More tools for the assistant (agent mode, macros, terminal ...), or null.
    IAiTools? AiTools => null;

    // The phone has decoded game-mode video up to this sequence number.
    void VideoAck(uint seq) { }
}

// Tools a platform adds to the assistant.
public interface IAiTools
{
    // OpenAI-style function definitions. agentMode: the user asked the AI to operate the PC's screen.
    IEnumerable<JsonObject> Definitions(bool agentMode);
    // Extra rules for the system prompt.
    string Prompt(bool agentMode);
    // Runs a tool; null when the name isn't one of these tools.
    Task<string?> RunAsync(string name, JsonObject args, IAssistantUi ui, CancellationToken ct);
}
