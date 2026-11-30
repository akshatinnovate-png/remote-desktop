using System.Runtime.InteropServices;
using RemoteDesktop.Core;

namespace RemoteDesktop.Agent.Features;

// H.264 encoding with Windows' built-in Media Foundation encoder (no extra download).
// Input: BGRA pixels; output: Annex-B access units (start codes, SPS/PPS before key frames),
// which the phone decodes with WebCodecs. Tuned for low latency: baseline profile, no
// B-frames, constant bit rate, a key frame every 2 seconds or on request.
sealed class H264Encoder : IDisposable
{
    readonly IMFTransform _mft;
    readonly ICodecAPI? _codec;
    readonly int _w;
    readonly int _h;
    readonly int _fps;
    readonly byte[] _nv12;
    readonly int _outSize;
    byte[]? _seqHeader;
    long _frame;
    bool _forceKey = true;

    public int Width => _w;
    public int Height => _h;

    public H264Encoder(int w, int h, int fps, int kbps)
    {
        _w = w;
        _h = h;
        _fps = fps;
        _nv12 = new byte[w * h * 3 / 2];
        MF.Check(MF.MFStartup(MF.MF_VERSION, 0), "MFStartup");
        var clsid = MF.CLSID_MSH264EncoderMFT;
        var iid = typeof(IMFTransform).GUID;
        MF.Check(MF.CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out var obj), "create H.264 encoder");
        _mft = (IMFTransform)obj;
        _codec = obj as ICodecAPI;

        try
        {
            if (_mft.GetAttributes(out var attrs) == 0 && attrs is not null) attrs.SetUINT32(MF.MF_LOW_LATENCY, 1);
        }
        catch (Exception)
        {
            // older Windows: fine without
        }

        // Output first (encoders need it before the input type).
        MF.Check(MF.MFCreateMediaType(out var outPtr), "MFCreateMediaType");
        try
        {
            var o = (IMFAttributes)Marshal.GetObjectForIUnknown(outPtr);
            o.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            o.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_H264);
            o.SetUINT32(MF.MF_MT_AVG_BITRATE, kbps * 1000);
            o.SetUINT64(MF.MF_MT_FRAME_SIZE, Pack(w, h));
            o.SetUINT64(MF.MF_MT_FRAME_RATE, Pack(fps, 1));
            o.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            o.SetUINT32(MF.MF_MT_INTERLACE_MODE, 2); // progressive
            o.SetUINT32(MF.MF_MT_MPEG2_PROFILE, 66); // baseline: no B-frames
            MF.Check(_mft.SetOutputType(0, outPtr, 0), "set H.264 output");
        }
        finally
        {
            Marshal.Release(outPtr);
        }

        MF.Check(MF.MFCreateMediaType(out var inPtr), "MFCreateMediaType");
        try
        {
            var i = (IMFAttributes)Marshal.GetObjectForIUnknown(inPtr);
            i.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            i.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
            i.SetUINT64(MF.MF_MT_FRAME_SIZE, Pack(w, h));
            i.SetUINT64(MF.MF_MT_FRAME_RATE, Pack(fps, 1));
            i.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            i.SetUINT32(MF.MF_MT_INTERLACE_MODE, 2);
            MF.Check(_mft.SetInputType(0, inPtr, 0), "set NV12 input");
        }
        finally
        {
            Marshal.Release(inPtr);
        }

        SetCodec(MF.CODECAPI_AVLowLatencyMode, true);
        SetCodec(MF.CODECAPI_AVEncCommonRateControlMode, 0u); // CBR
        SetCodec(MF.CODECAPI_AVEncCommonMeanBitRate, (uint)(kbps * 1000));
        SetCodec(MF.CODECAPI_AVEncMPVGOPSize, (uint)(fps * 2));
        SetCodec(MF.CODECAPI_AVEncMPVDefaultBPictureCount, 0u);

        _mft.GetOutputStreamInfo(0, out var info);
        _outSize = Math.Max(info.cbSize, w * h * 2);
        try
        {
            if (_mft.GetOutputCurrentType(0, out var cur) == 0 && cur != IntPtr.Zero)
            {
                var a = (IMFAttributes)Marshal.GetObjectForIUnknown(cur);
                if (a.GetBlobSize(MF.MF_MT_MPEG_SEQUENCE_HEADER, out var size) == 0 && size > 0)
                {
                    var blob = new byte[size];
                    if (a.GetBlob(MF.MF_MT_MPEG_SEQUENCE_HEADER, blob, size, out _) == 0) _seqHeader = blob;
                }
                Marshal.Release(cur);
            }
        }
        catch (Exception)
        {
        }
        _mft.ProcessMessage(MF.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
        _mft.ProcessMessage(MF.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
    }

    static ulong Pack(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

    void SetCodec(Guid api, object value)
    {
        if (_codec is null) return;
        try
        {
            var g = api;
            _codec.SetValue(ref g, ref value);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException)
        {
            // not every setting is supported by every encoder version
        }
    }

    public void RequestKeyFrame() => _forceKey = true;

    // Encodes one frame; returns zero or more access units (data, isKey).
    public List<(byte[] Data, bool Key)> Encode(byte[] bgra)
    {
        BgraToNv12(bgra, _nv12, _w, _h);
        if (_forceKey)
        {
            _forceKey = false;
            SetCodec(MF.CODECAPI_AVEncVideoForceKeyFrame, 1u);
        }
        MF.Check(MF.MFCreateMemoryBuffer(_nv12.Length, out var buffer), "buffer");
        buffer.Lock(out var ptr, out _, out _);
        Marshal.Copy(_nv12, 0, ptr, _nv12.Length);
        buffer.Unlock();
        buffer.SetCurrentLength(_nv12.Length);
        MF.Check(MF.MFCreateSample(out var sample), "sample");
        sample.AddBuffer(buffer);
        var duration = 10_000_000L / _fps;
        sample.SetSampleTime(_frame * duration);
        sample.SetSampleDuration(duration);
        _frame++;
        var hr = _mft.ProcessInput(0, sample, 0);
        Marshal.ReleaseComObject(sample);
        Marshal.ReleaseComObject(buffer);
        if (hr != 0 && hr != MF.MF_E_NOTACCEPTING) MF.Check(hr, "encode");

        var output = new List<(byte[], bool)>();
        while (true)
        {
            MF.Check(MF.MFCreateMemoryBuffer(_outSize, out var ob), "out buffer");
            MF.Check(MF.MFCreateSample(out var os), "out sample");
            os.AddBuffer(ob);
            var data = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = Marshal.GetComInterfaceForObject(os, typeof(IMFSample)) };
            var arr = new[] { data };
            hr = _mft.ProcessOutput(0, 1, arr, out _);
            Marshal.Release(data.pSample);
            if (arr[0].pEvents != IntPtr.Zero) Marshal.Release(arr[0].pEvents);
            if (hr == MF.MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                Marshal.ReleaseComObject(os);
                Marshal.ReleaseComObject(ob);
                break;
            }
            if (hr != 0)
            {
                Marshal.ReleaseComObject(os);
                Marshal.ReleaseComObject(ob);
                if (hr == MF.MF_E_TRANSFORM_STREAM_CHANGE) continue;
                MF.Check(hr, "encode output");
            }
            ob.Lock(out var op, out _, out var len);
            var bytes = new byte[len];
            Marshal.Copy(op, bytes, 0, len);
            ob.Unlock();
            var key = ((IMFAttributes)os).GetUINT32(MF.MFSampleExtension_CleanPoint, out var clean) == 0 && clean != 0;
            Marshal.ReleaseComObject(os);
            Marshal.ReleaseComObject(ob);
            if (key && _seqHeader is { Length: > 0 } && !StartsWithSps(bytes)) bytes = [.. _seqHeader, .. bytes];
            output.Add((bytes, key || StartsWithSps(bytes)));
        }
        return output;
    }

    static bool StartsWithSps(byte[] b)
    {
        // Annex-B: 00 00 01 or 00 00 00 01, then a NAL header whose type 7 = SPS.
        var i = b.Length > 4 && b[0] == 0 && b[1] == 0 && b[2] == 1 ? 3 : b.Length > 5 && b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 1 ? 4 : -1;
        return i > 0 && (b[i] & 0x1F) == 7;
    }

    // BT.601 limited range, the default the decoder assumes.
    static void BgraToNv12(byte[] src, byte[] dst, int w, int h)
    {
        var uv = w * h;
        Parallel.For(0, h / 2, row =>
        {
            for (int dy = 0; dy < 2; dy++)
            {
                var y = row * 2 + dy;
                var s = y * w * 4;
                var d = y * w;
                for (int x = 0; x < w; x++, s += 4)
                    dst[d + x] = (byte)(((66 * src[s + 2] + 129 * src[s + 1] + 25 * src[s] + 128) >> 8) + 16);
            }
            var s0 = row * 2 * w * 4;
            var o = uv + row * w;
            for (int x = 0; x < w; x += 2, s0 += 8)
            {
                int b = (src[s0] + src[s0 + 4] + src[s0 + w * 4] + src[s0 + w * 4 + 4]) >> 2;
                int g = (src[s0 + 1] + src[s0 + 5] + src[s0 + w * 4 + 1] + src[s0 + w * 4 + 5]) >> 2;
                int r = (src[s0 + 2] + src[s0 + 6] + src[s0 + w * 4 + 2] + src[s0 + w * 4 + 6]) >> 2;
                dst[o + x] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                dst[o + x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
            }
        });
    }

    public void Dispose()
    {
        try
        {
            _mft.ProcessMessage(MF.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero);
            _mft.ProcessMessage(MF.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero);
        }
        catch (Exception)
        {
        }
        Marshal.ReleaseComObject(_mft);
        MF.MFShutdown();
    }
}

// Game mode: captures the screen, encodes H.264 and sends it on media channel 2.
// The phone acknowledges what it has decoded; when it falls behind, frames are skipped
// before encoding (never after, which would break the picture).
sealed class GameStream(WindowsHost host) : IDisposable
{
    readonly object _lock = new();
    H264Encoder? _enc;
    CancellationTokenSource? _current;
    long _sent;
    long _acked;

    public void RequestKeyFrame() => _enc?.RequestKeyFrame();

    public void Ack(uint seq)
    {
        if (seq > Interlocked.Read(ref _acked)) Interlocked.Exchange(ref _acked, seq);
    }

    public async Task<System.Text.Json.Nodes.JsonObject> StartAsync(ISessionSink session, int screen, int maxW, int fps, int kbps, CancellationTokenSource stop)
    {
        fps = Math.Clamp(fps, 10, 60);
        kbps = Math.Clamp(kbps, 500, 20000);
        var first = await host.CaptureRawAsync(screen, Math.Clamp(maxW, 640, 1920), null) ?? throw new FeatureException("Couldn't capture the screen.");
        H264Encoder enc;
        try
        {
            enc = await Task.Run(() => new H264Encoder(first.W, first.H, fps, kbps));
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
        {
            throw new FeatureException($"Game mode isn't available on this PC ({ex.GetType().Name}). Picture mode still works.");
        }
        lock (_lock)
        {
            _current?.Cancel();
            _current = stop;
            _enc?.Dispose();
            _enc = enc;
            _sent = 0;
            _acked = 0;
        }
        _ = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, session.Closed);
            var interval = TimeSpan.FromSeconds(1.0 / fps);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var next = TimeSpan.Zero;
            byte[]? px = first.Px;
            var maxBehind = Math.Max(4, fps / 3);
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    next += interval;
                    var behind = Interlocked.Read(ref _sent) - Interlocked.Read(ref _acked);
                    if (behind <= maxBehind)
                    {
                        var shot = await host.CaptureRawAsync(screen, enc.Width, px);
                        if (shot is { } s && s.W == enc.Width && s.H == enc.Height)
                        {
                            px = s.Px;
                            foreach (var (data, key) in enc.Encode(s.Px))
                            {
                                var seq = (uint)Interlocked.Increment(ref _sent);
                                await session.SendMediaAsync(Protocol.MediaVideo, seq, key ? Protocol.MediaKey : (byte)0, data);
                            }
                        }
                        else if (shot is not null)
                        {
                            break; // the screen size changed: the phone restarts game mode
                        }
                    }
                    var wait = next - clock.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, linked.Token);
                    else if (wait < -interval * 10) next = clock.Elapsed; // fell far behind: don't try to catch up
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Log.Write($"[game] stopped: {ex.Message}");
            }
            try
            {
                await session.SendJsonAsync(new System.Text.Json.Nodes.JsonObject { ["t"] = "xs", ["op"] = "video", ["ended"] = true });
            }
            catch (Exception)
            {
            }
            lock (_lock)
            {
                if (_enc == enc)
                {
                    _enc = null;
                    _current = null;
                }
            }
            enc.Dispose();
        });
        return new System.Text.Json.Nodes.JsonObject { ["w"] = first.W, ["h"] = first.H, ["codec"] = "avc1.42E01F", ["fps"] = fps };
    }

    public void Dispose()
    {
        lock (_lock) _current?.Cancel();
    }
}

#pragma warning disable IDE1006 // COM names
[StructLayout(LayoutKind.Sequential)]
struct MFT_OUTPUT_STREAM_INFO
{
    public int dwFlags;
    public int cbSize;
    public int cbAlignment;
}

[StructLayout(LayoutKind.Sequential)]
struct MFT_OUTPUT_DATA_BUFFER
{
    public int dwStreamID;
    public IntPtr pSample;
    public int dwStatus;
    public IntPtr pEvents;
}

[ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFTransform
{
    [PreserveSig] int GetStreamLimits(out int inMin, out int inMax, out int outMin, out int outMax);
    [PreserveSig] int GetStreamCount(out int inputs, out int outputs);
    [PreserveSig] int GetStreamIDs(int inSize, IntPtr inIds, int outSize, IntPtr outIds);
    [PreserveSig] int GetInputStreamInfo(int id, IntPtr info);
    [PreserveSig] int GetOutputStreamInfo(int id, out MFT_OUTPUT_STREAM_INFO info);
    [PreserveSig] int GetAttributes(out IMFAttributes? attributes);
    [PreserveSig] int GetInputStreamAttributes(int id, out IntPtr attributes);
    [PreserveSig] int GetOutputStreamAttributes(int id, out IntPtr attributes);
    [PreserveSig] int DeleteInputStream(int id);
    [PreserveSig] int AddInputStreams(int count, IntPtr ids);
    [PreserveSig] int GetInputAvailableType(int id, int index, out IntPtr type);
    [PreserveSig] int GetOutputAvailableType(int id, int index, out IntPtr type);
    [PreserveSig] int SetInputType(int id, IntPtr type, int flags);
    [PreserveSig] int SetOutputType(int id, IntPtr type, int flags);
    [PreserveSig] int GetInputCurrentType(int id, out IntPtr type);
    [PreserveSig] int GetOutputCurrentType(int id, out IntPtr type);
    [PreserveSig] int GetInputStatus(int id, out int flags);
    [PreserveSig] int GetOutputStatus(out int flags);
    [PreserveSig] int SetOutputBounds(long lower, long upper);
    [PreserveSig] int ProcessEvent(int id, IntPtr evt);
    [PreserveSig] int ProcessMessage(int message, IntPtr param);
    [PreserveSig] int ProcessInput(int id, IMFSample sample, int flags);
    [PreserveSig] int ProcessOutput(int flags, int count, [In, Out] MFT_OUTPUT_DATA_BUFFER[] samples, out int status);
}

[ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFAttributes
{
    [PreserveSig] int GetItem(in Guid key, IntPtr value);
    [PreserveSig] int GetItemType(in Guid key, out int type);
    [PreserveSig] int CompareItem(in Guid key, IntPtr value, out bool result);
    [PreserveSig] int Compare(IntPtr theirs, int type, out bool result);
    [PreserveSig] int GetUINT32(in Guid key, out int value);
    [PreserveSig] int GetUINT64(in Guid key, out long value);
    [PreserveSig] int GetDouble(in Guid key, out double value);
    [PreserveSig] int GetGUID(in Guid key, out Guid value);
    [PreserveSig] int GetStringLength(in Guid key, out int length);
    [PreserveSig] int GetString(in Guid key, IntPtr buf, int size, out int length);
    [PreserveSig] int GetAllocatedString(in Guid key, out IntPtr value, out int length);
    [PreserveSig] int GetBlobSize(in Guid key, out int size);
    [PreserveSig] int GetBlob(in Guid key, [Out] byte[] buf, int size, out int written);
    [PreserveSig] int GetAllocatedBlob(in Guid key, out IntPtr buf, out int size);
    [PreserveSig] int GetUnknown(in Guid key, in Guid riid, out IntPtr obj);
    [PreserveSig] int SetItem(in Guid key, IntPtr value);
    [PreserveSig] int DeleteItem(in Guid key);
    [PreserveSig] int DeleteAllItems();
    [PreserveSig] int SetUINT32(in Guid key, int value);
    [PreserveSig] int SetUINT64(in Guid key, ulong value);
    [PreserveSig] int SetDouble(in Guid key, double value);
    [PreserveSig] int SetGUID(in Guid key, in Guid value);
    [PreserveSig] int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] int SetBlob(in Guid key, byte[] buf, int size);
    [PreserveSig] int SetUnknown(in Guid key, IntPtr unknown);
    [PreserveSig] int LockStore();
    [PreserveSig] int UnlockStore();
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetItemByIndex(int index, out Guid key, IntPtr value);
    [PreserveSig] int CopyAllItems(IntPtr dest);
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFSample
{
    // IMFAttributes (not used through this interface)
    void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09(); void A10();
    void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19(); void A20();
    void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29(); void A30();
    // IMFSample
    [PreserveSig] int GetSampleFlags(out int flags);
    [PreserveSig] int SetSampleFlags(int flags);
    [PreserveSig] int GetSampleTime(out long time);
    [PreserveSig] int SetSampleTime(long time);
    [PreserveSig] int GetSampleDuration(out long duration);
    [PreserveSig] int SetSampleDuration(long duration);
    [PreserveSig] int GetBufferCount(out int count);
    [PreserveSig] int GetBufferByIndex(int index, out IMFMediaBuffer buffer);
    [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    [PreserveSig] int RemoveBufferByIndex(int index);
    [PreserveSig] int RemoveAllBuffers();
    [PreserveSig] int GetTotalLength(out int length);
    [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
}

[ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFMediaBuffer
{
    [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
    [PreserveSig] int Unlock();
    [PreserveSig] int GetCurrentLength(out int length);
    [PreserveSig] int SetCurrentLength(int length);
    [PreserveSig] int GetMaxLength(out int length);
}

[ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ICodecAPI
{
    [PreserveSig] int IsSupported(ref Guid api);
    [PreserveSig] int IsModifiable(ref Guid api);
    [PreserveSig] int GetParameterRange(ref Guid api, IntPtr min, IntPtr max, IntPtr step);
    [PreserveSig] int GetParameterValues(ref Guid api, IntPtr values, IntPtr count);
    [PreserveSig] int GetDefaultValue(ref Guid api, IntPtr value);
    [PreserveSig] int GetValue(ref Guid api, IntPtr value);
    void SetValue(ref Guid api, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
}

static class MF
{
    public const int MF_VERSION = 0x00020070;
    public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const int MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001;
    public const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);

    public static readonly Guid CLSID_MSH264EncoderMFT = new("6ca50344-051a-4ded-9779-a43305165e35");
    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");
    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFShutdown();
    [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateSample(out IMFSample sample);
    [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateMemoryBuffer(int max, out IMFMediaBuffer buffer);
    [DllImport("ole32.dll", ExactSpelling = true)] public static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int ctx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new FeatureException($"Game mode isn't available on this PC ({what} failed, 0x{hr:X8}). Picture mode still works.");
    }
}
