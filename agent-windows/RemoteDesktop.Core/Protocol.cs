// C# port of public/js/protocol.js. Must stay byte-for-byte compatible with it;
// see docs/PROTOCOL.md. The interop test (test/interop-csharp.test.js) checks this.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

public static class Protocol
{
    public const int Version = 1;
    public const int Pbkdf2Iterations = 310_000;

    public const byte MsgJson = 1;
    public const byte MsgFrame = 2;
    public const byte MsgFileChunk = 3;
    // Media: channel u8, seq u32, flags u8, then the payload (a camera JPEG or an H.264 access unit).
    public const byte MsgMedia = 5;
    public const byte MediaCamera = 1;
    public const byte MediaVideo = 2;
    public const byte MediaKey = 1; // flags: an H.264 key frame (decoding can start here)
    public const byte MsgFrameRects = 4;

    public const byte DirPhone = 1;
    public const byte DirAgent = 2;

    public const string AuthProofText = "prd-auth-v1";
    static readonly byte[] LabelHello = Encoding.ASCII.GetBytes("prd-hello-v1");
    static readonly byte[] LabelRegister = Encoding.ASCII.GetBytes("prd-register-v1");
    static readonly byte[] LabelSession = Encoding.ASCII.GetBytes("prd-session-v1");

    // ---------- codes ----------

    public static string GenerateCode()
    {
        Span<byte> r = stackalloc byte[8];
        RandomNumberGenerator.Fill(r);
        ulong n = BinaryPrimitives.ReadUInt64BigEndian(r);
        return (100_000_000UL + n % 900_000_000UL).ToString();
    }

    public static string FormatCode(string code) =>
        code.Length == 9 ? $"{code[..3]} {code[3..6]} {code[6..]}" : code;

    public static string Fingerprint(byte[] idKeyRaw)
    {
        var hash = SHA256.HashData(idKeyRaw);
        var hex = Convert.ToHexString(hash, 0, 8);
        return $"{hex[..4]} {hex[4..8]} {hex[8..12]} {hex[12..16]}";
    }

    // ---------- keys ----------

    public static byte[] ExportRawPublic(ECParameters p)
    {
        var raw = new byte[65];
        raw[0] = 0x04;
        p.Q.X!.CopyTo(raw, 1);
        p.Q.Y!.CopyTo(raw, 33);
        return raw;
    }

    public static ECParameters ImportRawPublic(byte[] raw)
    {
        if (raw.Length != 65 || raw[0] != 0x04) throw new CryptographicException("Bad public key");
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = raw[1..33], Y = raw[33..65] },
        };
    }

    public static byte[] Sign(ECDsa key, byte[] data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(byte[] publicRaw, byte[] signature, byte[] data)
    {
        try
        {
            using var key = ECDsa.Create(ImportRawPublic(publicRaw));
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static byte[] RegisterSignedData(byte[] nonce, string code) =>
        Concat(LabelRegister, nonce, Encoding.ASCII.GetBytes(code));

    public static byte[] HelloSignedData(byte[] eph, byte[] nonce, byte[] salt, int iterations)
    {
        var it = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(it, (uint)iterations);
        return Concat(LabelHello, eph, nonce, salt, it);
    }

    public static byte[] DerivePasswordKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, 32);

    // HKDF-SHA256(ikm = ECDH secret || pwKey, salt = nonce, info = label || agentEph || phoneEph)
    public static byte[] DeriveSessionKey(ECDiffieHellman mine, byte[] theirPublicRaw, byte[] pwKey, byte[] nonce, byte[] agentEph, byte[] phoneEph)
    {
        using var theirs = ECDiffieHellman.Create(ImportRawPublic(theirPublicRaw));
        var shared = mine.DeriveRawSecretAgreement(theirs.PublicKey);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, Concat(shared, pwKey), 32, nonce, Concat(LabelSession, agentEph, phoneEph));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    // ---------- message encoding ----------

    public static byte[] EncodeJson(JsonNode node)
    {
        var json = Encoding.UTF8.GetBytes(node.ToJsonString());
        var buf = new byte[1 + json.Length];
        buf[0] = MsgJson;
        json.CopyTo(buf, 1);
        return buf;
    }

    public static byte[] EncodeFrame(uint id, int streamW, int streamH, int x, int y, int w, int h, ReadOnlySpan<byte> jpeg)
    {
        var buf = new byte[17 + jpeg.Length];
        buf[0] = MsgFrame;
        var s = buf.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(s[1..], id);
        BinaryPrimitives.WriteUInt16BigEndian(s[5..], (ushort)streamW);
        BinaryPrimitives.WriteUInt16BigEndian(s[7..], (ushort)streamH);
        BinaryPrimitives.WriteUInt16BigEndian(s[9..], (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(s[11..], (ushort)y);
        BinaryPrimitives.WriteUInt16BigEndian(s[13..], (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(s[15..], (ushort)h);
        jpeg.CopyTo(s[17..]);
        return buf;
    }

    // id u32, streamW u16, streamH u16, count u16, then per rect: x, y, w, h (u16), len u32, JPEG.
    public static byte[] EncodeFrameRects(uint id, int streamW, int streamH, IReadOnlyList<FrameRect> rects)
    {
        var buf = new byte[11 + rects.Sum(r => 12 + r.Jpeg.Length)];
        var s = buf.AsSpan();
        s[0] = MsgFrameRects;
        BinaryPrimitives.WriteUInt32BigEndian(s[1..], id);
        BinaryPrimitives.WriteUInt16BigEndian(s[5..], (ushort)streamW);
        BinaryPrimitives.WriteUInt16BigEndian(s[7..], (ushort)streamH);
        BinaryPrimitives.WriteUInt16BigEndian(s[9..], (ushort)rects.Count);
        var off = 11;
        foreach (var r in rects)
        {
            BinaryPrimitives.WriteUInt16BigEndian(s[off..], (ushort)r.X);
            BinaryPrimitives.WriteUInt16BigEndian(s[(off + 2)..], (ushort)r.Y);
            BinaryPrimitives.WriteUInt16BigEndian(s[(off + 4)..], (ushort)r.W);
            BinaryPrimitives.WriteUInt16BigEndian(s[(off + 6)..], (ushort)r.H);
            BinaryPrimitives.WriteUInt32BigEndian(s[(off + 8)..], (uint)r.Jpeg.Length);
            r.Jpeg.CopyTo(s[(off + 12)..]);
            off += 12 + r.Jpeg.Length;
        }
        return buf;
    }

    public static byte[] EncodeMedia(byte channel, uint seq, byte flags, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[7 + payload.Length];
        buf[0] = MsgMedia;
        buf[1] = channel;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(2), seq);
        buf[6] = flags;
        payload.CopyTo(buf.AsSpan(7));
        return buf;
    }

    public static byte[] EncodeFileChunk(uint rid, ReadOnlySpan<byte> data)
    {
        var buf = new byte[5 + data.Length];
        buf[0] = MsgFileChunk;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1), rid);
        data.CopyTo(buf.AsSpan(5));
        return buf;
    }

    public static JsonObject? DecodeJson(byte[] plain)
    {
        if (plain.Length < 1 || plain[0] != MsgJson) return null;
        return JsonNode.Parse(plain.AsSpan(1)) as JsonObject;
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var buf = new byte[parts.Sum(p => p.Length)];
        int off = 0;
        foreach (var p in parts)
        {
            p.CopyTo(buf, off);
            off += p.Length;
        }
        return buf;
    }
}

// Encrypted records: IV(12) || ciphertext || tag(16), IV = [dir,0,0,0,counter u64 BE].
// The receiver only accepts the exact next counter from the peer's direction.
public sealed class SecureChannel : IDisposable
{
    readonly AesGcm _aes;
    readonly byte _sendDir;
    readonly byte _recvDir;
    ulong _sendCounter;
    ulong _recvCounter;

    public SecureChannel(byte[] key, byte myDir)
    {
        _aes = new AesGcm(key, 16);
        _sendDir = myDir;
        _recvDir = myDir == Protocol.DirPhone ? Protocol.DirAgent : Protocol.DirPhone;
    }

    static byte[] Iv(byte dir, ulong counter)
    {
        var iv = new byte[12];
        iv[0] = dir;
        BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(4), counter);
        return iv;
    }

    // Not thread-safe: callers serialise seal+send so counters go out in order.
    public byte[] Seal(ReadOnlySpan<byte> plain)
    {
        var iv = Iv(_sendDir, _sendCounter++);
        var rec = new byte[12 + plain.Length + 16];
        iv.CopyTo(rec, 0);
        _aes.Encrypt(iv, plain, rec.AsSpan(12, plain.Length), rec.AsSpan(12 + plain.Length, 16));
        return rec;
    }

    public byte[] Open(ReadOnlySpan<byte> record)
    {
        if (record.Length < 28) throw new CryptographicException("Record too short");
        var expected = Iv(_recvDir, _recvCounter);
        if (!record[..12].SequenceEqual(expected)) throw new CryptographicException("Unexpected record counter");
        var ctLen = record.Length - 28;
        var plain = new byte[ctLen];
        _aes.Decrypt(expected, record.Slice(12, ctLen), record.Slice(12 + ctLen, 16), plain);
        _recvCounter++;
        return plain;
    }

    public void Dispose() => _aes.Dispose();
}
