using System.Security.Cryptography;
using System.Text.Json;

namespace RemoteDesktop.Core;

// Everything the PC needs to remember. Contains the identity private key and the
// password key, so on Windows it lives in a folder only SYSTEM and admins can read.
public sealed class AgentConfig
{
    public string Code { get; set; } = "";
    public string IdentityPkcs8 { get; set; } = "";
    public string ServerUrl { get; set; } = "";
    public string? PasswordSalt { get; set; }
    public string? PasswordKey { get; set; }
    public int PasswordIterations { get; set; }

    // AI assistant (Groq, OpenAI-compatible API). Empty key = assistant off.
    public string GroqApiKey { get; set; } = "";
    public string AiModel { get; set; } = "openai/gpt-oss-120b";
    public string AiBaseUrl { get; set; } = "https://api.groq.com/openai/v1";

    public bool HasAi => !string.IsNullOrWhiteSpace(GroqApiKey);

    // Find my phone: this PC's key for reading phones' location reports, and the paired phones.
    public string PhoneBoxPkcs8 { get; set; } = "";
    public List<PairedPhone> Phones { get; set; } = [];
    public string FinderMessage { get; set; } = "";

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public bool HasPassword => !string.IsNullOrEmpty(PasswordKey) && !string.IsNullOrEmpty(PasswordSalt) && PasswordIterations > 0;

    public static AgentConfig CreateNew()
    {
        using var id = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new AgentConfig
        {
            Code = Protocol.GenerateCode(),
            IdentityPkcs8 = Convert.ToBase64String(id.ExportPkcs8PrivateKey()),
        };
    }

    public static AgentConfig? Load(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path));
    }

    public static AgentConfig LoadOrCreate(string path)
    {
        var cfg = Load(path);
        if (cfg is { Code.Length: 9, IdentityPkcs8.Length: > 0 }) return cfg;
        cfg = CreateNew();
        cfg.Save(path);
        return cfg;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public void SetPassword(string password)
    {
        if (password.Length < 8) throw new ArgumentException("The password must be at least 8 characters.");
        var salt = RandomNumberGenerator.GetBytes(16);
        PasswordSalt = Convert.ToBase64String(salt);
        PasswordIterations = Protocol.Pbkdf2Iterations;
        PasswordKey = Convert.ToBase64String(Protocol.DerivePasswordKey(password, salt, PasswordIterations));
    }

    public ECDsa LoadIdentity()
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(IdentityPkcs8), out _);
        return key;
    }

    public byte[] IdentityPublicRaw()
    {
        using var key = LoadIdentity();
        return Protocol.ExportRawPublic(key.ExportParameters(false));
    }

    public string Fingerprint() => Protocol.Fingerprint(IdentityPublicRaw());

    public ECDiffieHellman LoadPhoneBoxKey()
    {
        if (string.IsNullOrEmpty(PhoneBoxPkcs8))
        {
            using var k = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            PhoneBoxPkcs8 = Convert.ToBase64String(k.ExportPkcs8PrivateKey());
        }
        var key = ECDiffieHellman.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(PhoneBoxPkcs8), out _);
        return key;
    }

    public byte[] PhoneBoxPublicRaw()
    {
        using var k = LoadPhoneBoxKey();
        return Protocol.ExportRawPublic(k.ExportParameters(false));
    }

    // "https://example.com/" -> "wss://example.com"
    public static string ToWebSocketUrl(string serverUrl)
    {
        var u = serverUrl.Trim().TrimEnd('/');
        if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + u[8..];
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + u[7..];
        if (u.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) return u;
        return "wss://" + u;
    }
}
