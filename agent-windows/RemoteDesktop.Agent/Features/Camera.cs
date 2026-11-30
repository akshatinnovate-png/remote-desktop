using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using RemoteDesktop.Core;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace RemoteDesktop.Agent.Features;

// The PC's webcam, shared by the live view, the motion alarm and intruder photos.
// It is opened only while something needs it (Windows then shows the camera light),
// and closed a few seconds after the last user lets go.
sealed class Camera : IDisposable
{
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly ImageCodecInfo _jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    MediaCapture? _capture;
    MediaFrameReader? _reader;
    string? _deviceId;
    int _users;
    byte[]? _latest; // BGRA pixels of the newest frame
    int _w;
    int _h;
    long _frameNo;
    CancellationTokenSource? _closeTimer;

    public static async Task<JsonArray> ListAsync()
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        return new JsonArray(devices.Select(d => (JsonNode)new JsonObject { ["id"] = d.Id, ["name"] = d.Name }).ToArray());
    }

    public long FrameNo => Interlocked.Read(ref _frameNo);

    // Starts using the camera; dispose the result to stop.
    public async Task<IDisposable> UseAsync(string? deviceId = null)
    {
        await _lock.WaitAsync();
        try
        {
            _closeTimer?.Cancel();
            if (_capture is not null && deviceId is not null && deviceId != _deviceId) await CloseLocked();
            if (_capture is null) await OpenLocked(deviceId);
            _users++;
            return new Lease(this);
        }
        finally
        {
            _lock.Release();
        }
    }

    sealed class Lease(Camera cam) : IDisposable
    {
        int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) cam.Release();
        }
    }

    void Release()
    {
        _ = Task.Run(async () =>
        {
            await _lock.WaitAsync();
            try
            {
                if (--_users > 0) return;
                var timer = new CancellationTokenSource();
                _closeTimer = timer;
                _ = Task.Delay(4000, timer.Token).ContinueWith(async t =>
                {
                    if (t.IsCanceled) return;
                    await _lock.WaitAsync();
                    try
                    {
                        if (_users == 0) await CloseLocked();
                    }
                    finally
                    {
                        _lock.Release();
                    }
                }, TaskScheduler.Default);
            }
            finally
            {
                _lock.Release();
            }
        });
    }

    async Task OpenLocked(string? deviceId)
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        if (devices.Count == 0) throw new FeatureException("This PC has no camera.");
        var device = devices.FirstOrDefault(d => d.Id == deviceId) ?? devices.FirstOrDefault(d => d.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front) ?? devices[0];
        var capture = new MediaCapture();
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = device.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
            });
        }
        catch (UnauthorizedAccessException)
        {
            capture.Dispose();
            throw new FeatureException("Windows blocked the camera. On the PC: Settings → Privacy → Camera → allow desktop apps.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            capture.Dispose();
            throw new FeatureException($"The camera couldn't start ({ex.Message.Trim()}). Is another app using it?");
        }
        var source = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                     ?? throw new FeatureException("The camera has no picture stream.");
        var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        reader.FrameArrived += OnFrame;
        var status = await reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
        {
            reader.Dispose();
            capture.Dispose();
            throw new FeatureException($"The camera couldn't start ({status}).");
        }
        _capture = capture;
        _reader = reader;
        _deviceId = device.Id;
        Log.Write($"[camera] on: {device.Name}");
    }

    async Task CloseLocked()
    {
        if (_reader is not null)
        {
            _reader.FrameArrived -= OnFrame;
            try
            {
                await _reader.StopAsync();
            }
            catch (Exception)
            {
            }
            _reader.Dispose();
            _reader = null;
        }
        _capture?.Dispose();
        _capture = null;
        _latest = null;
        Log.Write("[camera] off");
    }

    void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using var frame = sender.TryAcquireLatestFrame();
        var bmp = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (bmp is null) return;
        using var converted = bmp.BitmapPixelFormat == BitmapPixelFormat.Bgra8 ? null : SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        var src = converted ?? bmp;
        var pixels = new byte[src.PixelWidth * src.PixelHeight * 4];
        src.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
        _w = src.PixelWidth;
        _h = src.PixelHeight;
        Volatile.Write(ref _latest, pixels);
        Interlocked.Increment(ref _frameNo);
    }

    // Waits for a frame newer than 'after' (up to the timeout); null if none came.
    public async Task<(byte[] Bgra, int W, int H)?> NextFrameAsync(long after, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var px = Volatile.Read(ref _latest);
            if (px is not null && FrameNo > after) return (px, _w, _h);
            await Task.Delay(30);
        }
        return null;
    }

    public byte[] Jpeg(byte[] bgra, int w, int h, int maxW, long quality)
    {
        using var full = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        var data = full.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < h; y++) Marshal.Copy(bgra, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
        }
        finally
        {
            full.UnlockBits(data);
        }
        var scale = Math.Min(1.0, maxW / (double)w);
        using var small = scale < 1 ? new Bitmap(full, (int)(w * scale), (int)(h * scale)) : (Bitmap)full.Clone();
        using var ms = new MemoryStream();
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        small.Save(ms, _jpeg, p);
        return ms.ToArray();
    }

    // A small grey picture for motion detection.
    public static byte[] Thumb(byte[] bgra, int w, int h, int tw = 64, int th = 48)
    {
        var g = new byte[tw * th];
        for (int y = 0; y < th; y++)
        for (int x = 0; x < tw; x++)
        {
            var i = ((y * h / th) * w + x * w / tw) * 4;
            g[y * tw + x] = (byte)((bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8);
        }
        return g;
    }

    public void Dispose()
    {
        _lock.Wait();
        try
        {
            CloseLocked().GetAwaiter().GetResult();
        }
        finally
        {
            _lock.Release();
        }
    }
}

// Camera live view, the motion alarm ("CCTV") and intruder photos.
sealed class Security(WindowsFeatures f)
{
    readonly Camera _cam = new();
    CancellationTokenSource? _cctv;
    string CapturesDir => Path.Combine(AppPaths.DataDir, "captures");

    public Camera Cam => _cam;

    // Live view: JPEG pictures on media channel 1 until the phone stops it or leaves.
    public async Task<JsonObject> StartLiveAsync(ISessionSink session, string? deviceId, int fps, CancellationTokenSource stop)
    {
        var lease = await _cam.UseAsync(deviceId);
        var first = await _cam.NextFrameAsync(0, TimeSpan.FromSeconds(6));
        if (first is null)
        {
            lease.Dispose();
            throw new FeatureException("The camera didn't send a picture. Is it covered or used by another app?");
        }
        var delay = 1000 / Math.Clamp(fps, 1, 15);
        _ = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, session.Closed);
            uint seq = 0;
            long last = 0;
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var fr = await _cam.NextFrameAsync(last, TimeSpan.FromSeconds(5));
                    if (fr is { } frame)
                    {
                        last = _cam.FrameNo;
                        var jpeg = _cam.Jpeg(frame.Bgra, frame.W, frame.H, 960, 60);
                        await session.SendMediaAsync(Protocol.MediaCamera, ++seq, 0, jpeg);
                    }
                    await Task.Delay(delay, linked.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
            }
            finally
            {
                lease.Dispose();
            }
        });
        return new JsonObject { ["w"] = first.Value.W, ["h"] = first.Value.H };
    }

    // Takes one photo now (opening the camera briefly if needed) and saves it.
    public async Task<(string Id, byte[] Jpeg)?> CaptureAsync(string kind)
    {
        try
        {
            using var lease = await _cam.UseAsync();
            // Skip the first frames: cameras start dark while adjusting exposure.
            var start = _cam.FrameNo;
            await _cam.NextFrameAsync(start + 8, TimeSpan.FromSeconds(3));
            var fr = await _cam.NextFrameAsync(0, TimeSpan.FromSeconds(3));
            if (fr is null) return null;
            var jpeg = _cam.Jpeg(fr.Value.Bgra, fr.Value.W, fr.Value.H, 1280, 80);
            return (Save(kind, jpeg), jpeg);
        }
        catch (FeatureException ex)
        {
            Log.Write($"[security] no photo: {ex.Message}");
            return null;
        }
    }

    string Save(string kind, byte[] jpeg)
    {
        Directory.CreateDirectory(CapturesDir);
        var id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{kind}";
        File.WriteAllBytes(Path.Combine(CapturesDir, id + ".jpg"), jpeg);
        // Keep the newest 60.
        foreach (var old in new DirectoryInfo(CapturesDir).GetFiles("*.jpg").OrderByDescending(x => x.Name).Skip(60)) old.Delete();
        return id;
    }

    public JsonArray Captures()
    {
        if (!Directory.Exists(CapturesDir)) return [];
        return new JsonArray(new DirectoryInfo(CapturesDir).GetFiles("*.jpg").OrderByDescending(x => x.Name).Take(60).Select(x =>
        {
            var id = Path.GetFileNameWithoutExtension(x.Name);
            var kind = id.Split('-').LastOrDefault() ?? "";
            return (JsonNode)new JsonObject { ["id"] = id, ["kind"] = kind, ["at"] = new DateTimeOffset(x.CreationTimeUtc).ToUnixTimeMilliseconds(), ["size"] = x.Length };
        }).ToArray());
    }

    public byte[] Capture(string id)
    {
        if (id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw new FeatureException("Unknown photo.");
        var path = Path.Combine(CapturesDir, id + ".jpg");
        if (!File.Exists(path)) throw new FeatureException("That photo was deleted.");
        return File.ReadAllBytes(path);
    }

    public void DeleteCapture(string id)
    {
        if (id == "all")
        {
            if (Directory.Exists(CapturesDir)) foreach (var x in Directory.GetFiles(CapturesDir, "*.jpg")) File.Delete(x);
            return;
        }
        _ = Capture(id);
        File.Delete(Path.Combine(CapturesDir, id + ".jpg"));
    }

    // ----- motion alarm -----

    public bool Armed => _cctv is not null;

    public void Arm(bool on, int sensitivity)
    {
        _cctv?.Cancel();
        _cctv = null;
        var settings = f.Store.Obj("cctv");
        settings["armed"] = on;
        settings["sensitivity"] = Math.Clamp(sensitivity, 1, 5);
        f.Store.Set("cctv", settings);
        if (on) StartWatch(Math.Clamp(sensitivity, 1, 5));
    }

    public void RestoreArmed()
    {
        var s = f.Store.Obj("cctv");
        if (s["armed"] is JsonValue v && v.TryGetValue<bool>(out var on) && on) StartWatch((int?)s["sensitivity"] ?? 3);
    }

    void StartWatch(int sensitivity)
    {
        var cts = new CancellationTokenSource();
        _cctv = cts;
        // Fraction of the picture that must change: 1 (least sensitive) = 25% ... 5 = 3%.
        var threshold = new[] { 0.25, 0.15, 0.09, 0.05, 0.03 }[sensitivity - 1];
        _ = Task.Run(async () =>
        {
            IDisposable? lease = null;
            try
            {
                lease = await _cam.UseAsync();
                byte[]? prev = null;
                var hits = 0;
                var cooldownUntil = DateTime.MinValue;
                long last = 0;
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(500, cts.Token);
                    var fr = await _cam.NextFrameAsync(last, TimeSpan.FromSeconds(5));
                    if (fr is null) continue;
                    last = _cam.FrameNo;
                    var thumb = Camera.Thumb(fr.Value.Bgra, fr.Value.W, fr.Value.H);
                    if (prev is not null)
                    {
                        var changed = 0;
                        for (int i = 0; i < thumb.Length; i++)
                            if (Math.Abs(thumb[i] - prev[i]) > 28) changed++;
                        hits = changed > thumb.Length * threshold ? hits + 1 : 0;
                        if (hits >= 2 && DateTime.UtcNow > cooldownUntil)
                        {
                            hits = 0;
                            cooldownUntil = DateTime.UtcNow.AddSeconds(60);
                            var jpeg = _cam.Jpeg(fr.Value.Bgra, fr.Value.W, fr.Value.H, 1280, 80);
                            var id = Save("motion", jpeg);
                            f.Event("motion", "Movement in front of the PC", $"The camera on {Environment.MachineName} saw movement at {DateTime.Now:HH:mm}. Photo saved ({id}).", true, jpeg);
                        }
                    }
                    prev = thumb;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (FeatureException ex)
            {
                f.Event("motion", "Motion alarm stopped", ex.Message, true);
                _cctv = null;
            }
            finally
            {
                lease?.Dispose();
            }
        });
    }
}
