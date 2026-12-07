using System.Runtime.InteropServices;

namespace LcdHub;

internal enum LcdWire { Hid, Ly }

/// <summary>
/// A supported panel that is plugged in. <see cref="Id"/> survives replugs and restarts, so
/// it keys what the panel was last told to show; <see cref="Path"/> is this connection.
/// </summary>
internal sealed record LcdDevice(string Path, string Id, int Width, int Height, LcdWire Wire);

/// <summary>
/// Drives one Thermalright USB LCD. Callers hand it finished top-down BGRX frames of
/// <see cref="Width"/>×<see cref="Height"/>; everything about the device — its wire, the
/// handshake, which way up it is mounted, JPEG encoding, reconnecting, and the keepalive —
/// stays in here. Protocols per github.com/Lexonight1/thermalright-trcc-linux:
/// <list type="bullet">
/// <item>0416:5302 Trofeo Vision LCD, 1280×480, HID reports ("type 2", hid_lcd.py).</item>
/// <item>0416:5408 Trofeo Vision 9.16", 1920×462, and the 11", 1920×440, USB bulk through the
/// WinUSB driver Windows binds from the panel's own descriptors ("LY", ly_lcd.py). They share the
/// USB id, so the size comes from the handshake.</item>
/// </list>
/// Both firmwares drop back to their own screen ~2–3 s after the last frame, so a background
/// thread resends the latest frame every second whether or not it changed.
/// </summary>
internal sealed class LcdPanel : IDisposable
{
    private const int ResendMs = 1000;
    private const int ReconnectMs = 5000;
    private const long JpegQuality = 90;
    // Busy video at q90 runs ~200 KB a frame, which the 1280×480's ~3.6 MB/s link caps near
    // 17 fps; q70 roughly halves that. Its firmware tops out at ~56 fps however small the
    // frame, the 9.16"'s at ~24.
    private const long MotionJpegQuality = 70;
    // TRCC never sends a JPEG this big, and the 9.16" silently keeps its previous picture
    // when given one.
    private const int MaxJpegBytes = 450_000;
    // How long a fade from one picture to the next takes; the steps come as fast as the link allows.
    private const int FadeMs = 400;

    // The 9.16"'s device interface, declared in its MS OS 2.0 descriptors.
    private static readonly Guid LyInterface = new("3876E417-E089-4BCC-BBF8-47ABA55E46FB");

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _stopped = new(false);
    private readonly Thread _thread;
    private uint[]? _pendingPixels;
    private bool _pendingMotion, _pendingFade;
    private volatile int _brightness = 100;

    /// <summary>Starts driving the device; the first frame goes out once it answers.</summary>
    public LcdPanel(LcdDevice device)
    {
        Device = device;
        _thread = new Thread(Run) { IsBackground = true, Name = $"LcdPanel {device.Id}" };
        _thread.Start();
    }

    public LcdDevice Device { get; }
    public int Width => Device.Width;
    public int Height => Device.Height;

    /// <summary>Supported panels plugged in right now. Cheap; fine to call every second.</summary>
    public static List<LcdDevice> FindDevices()
    {
        var found = new List<LcdDevice>();
        LcdNative.HidD_GetHidGuid(out var hid);
        foreach (var path in InterfacePaths(hid))
            if (path.Contains("vid_0416&pid_5302", StringComparison.OrdinalIgnoreCase))
                found.Add(new LcdDevice(path, "0416:5302", 1280, 480, LcdWire.Hid));
        foreach (var path in InterfacePaths(LyInterface))
        {
            // \\?\USB#VID_0416&PID_5408#<serial>#{interface}
            var parts = path.Split('#');
            if (parts.Length > 2 && parts[1].Equals("vid_0416&pid_5408", StringComparison.OrdinalIgnoreCase)
                && LySize(path) is var (width, height))
                found.Add(new LcdDevice(path, "0416:5408:" + parts[2], width, height, LcdWire.Ly));
        }
        return found;
    }

    /// <summary>
    /// Each LY path's size, from a handshake on a pool thread: the 9.16" and the 11" share a USB
    /// id, and a handshake can take a second, too long for the caller's thread. The path counts as
    /// absent until its probe has answered. One that couldn't be asked (TRCC holding it, a model
    /// we don't know) is asked again ReconnectMs after it started.
    /// </summary>
    private static readonly Dictionary<string, (Task<(int Width, int Height)?> Size, long RetryAt)> LyProbes = new();

    private static (int Width, int Height)? LySize(string path)
    {
        lock (LyProbes)
        {
            if (!LyProbes.TryGetValue(path, out var probe)
                || (probe.Size.IsCompleted && !(probe.Size.IsCompletedSuccessfully && probe.Size.Result is not null)
                    && Environment.TickCount64 >= probe.RetryAt))
                LyProbes[path] = probe = (Task.Run<(int, int)?>(() =>
                {
                    using var link = LyLink.Connect(path);
                    return link is null ? null : (link.Width, link.Height);
                }), Environment.TickCount64 + ReconnectMs);
            return probe.Size.IsCompletedSuccessfully ? probe.Size.Result : null;
        }
    }

    /// <summary>
    /// Queues a Width×Height top-down BGRX frame. Keeps the array and never changes it, so the
    /// caller mustn't either. Only the newest
    /// frame is kept, so a caller outrunning the panel just loses frames. <paramref name="motion"/>
    /// marks one of a moving sequence, which trades sharpness for frame rate. <paramref name="fade"/>
    /// blends over from whatever is on the panel, mid-fade included, instead of cutting.
    /// </summary>
    public void Present(uint[] pixels, bool motion = false, bool fade = false)
    {
        if (pixels.Length != Width * Height) throw new ArgumentException("frame size", nameof(pixels));
        lock (_gate)
        {
            // A fade asked for stays asked for when a newer frame replaces this one unseen.
            _pendingFade = fade || (_pendingFade && _pendingPixels is not null);
            _pendingPixels = pixels;
            _pendingMotion = motion;
        }
        _wake.Set();
    }

    /// <summary>
    /// Percent, 0 to 100. Applied to every frame on its way out, and the frame on the panel is
    /// sent again at once when it changes.
    /// </summary>
    public int Brightness
    {
        get => _brightness;
        set
        {
            value = Math.Clamp(value, 0, 100);
            if (value == _brightness) return;
            _brightness = value;
            _wake.Set();
        }
    }

    /// <summary>
    /// What the panel shows now, upright and at full brightness, for the preview window; null
    /// before the first frame. Never changed once set, so it's safe to read from any thread.
    /// </summary>
    public uint[]? Shown => Volatile.Read(ref _shown);
    private uint[]? _shown;

    /// <summary>
    /// A frame is queued that the panel hasn't taken yet, so one presented now would replace
    /// it unseen. Lets a producer skip the work of making frames faster than the panel shows them.
    /// </summary>
    public bool HasPendingFrame
    {
        get { lock (_gate) return _pendingPixels is not null; }
    }

    /// <summary>Stops sending; the panel reverts to its own screen a few seconds later.</summary>
    public void Dispose()
    {
        _stopped.Set();
        _wake.Set();
        if (_thread.Join(2000))
        {
            _wake.Dispose();
            _stopped.Dispose();
        }
    }

    private void Run()
    {
        Link? link = null;
        byte[]? frame = null;
        long lastDumpMs = 0;
        // What is on the panel, upright, and while fading, what it fades between.
        uint[]? shown = null, fadeFrom = null, fadeTo = null;
        bool fadeToMotion = false;
        long fadeStart = 0;
        var fadeSteps = 0;
        var sentBrightness = 100;
        try
        {
            while (!_stopped.IsSet)
            {
                if (link is null)
                {
                    link = Device.Wire == LcdWire.Hid ? HidLink.Connect(Device.Path) : LyLink.Connect(Device.Path);
                    // Frames keep arriving meanwhile, so wait on the stop signal, not on them.
                    if (link is null) { _stopped.Wait(ReconnectMs); continue; }
                }

                uint[]? pixels;
                bool motion, fade;
                lock (_gate)
                {
                    (pixels, motion, fade) = (_pendingPixels, _pendingMotion, _pendingFade);
                    (_pendingPixels, _pendingFade) = (null, false);
                }
                if (pixels is not null)
                {
                    if (fade && shown is not null) (fadeFrom, fadeTo, fadeToMotion, fadeStart, fadeSteps) = (shown, pixels, motion, Environment.TickCount64, 0);
                    else fadeTo = null;
                }
                if (fadeTo is not null)
                {
                    var t = (Environment.TickCount64 - fadeStart) / (double)FadeMs;
                    if (t >= 1)
                    {
                        (pixels, motion, fadeTo) = (fadeTo, fadeToMotion, null);
                        Diagnose.Log($"lcd {Device.Id}: faded in {fadeSteps} steps");
                    }
                    else (pixels, motion, fadeSteps) = (Blend(fadeFrom!, fadeTo, t), true, fadeSteps + 1);
                }
                var brightness = _brightness;
                if (pixels is null && shown is not null && brightness != sentBrightness) (pixels, motion) = (shown, false);
                if (pixels is not null)
                {
                    shown = pixels;
                    Volatile.Write(ref _shown, pixels);
                    sentBrightness = brightness;
                    // Encode turns an upside-down panel's frame over in place, and dimming
                    // changes it too; keep shown upright and at full brightness.
                    var encoded = link.UpsideDown || brightness < 100 ? (uint[])pixels.Clone() : pixels;
                    if (brightness < 100) Dim(encoded, brightness);
                    if (Encode(encoded, motion, link.UpsideDown, ref lastDumpMs) is { } jpeg) frame = link.Frame(jpeg);
                }

                if (frame is not null && !link.Write(frame))
                {
                    Diagnose.Log($"lcd {Device.Id}: frame write failed, reconnecting");
                    link.Dispose();
                    link = null;
                    continue;
                }
                // Mid-fade the next step goes out as soon as this one has.
                if (fadeTo is null) _wake.WaitOne(ResendMs);
            }
        }
        catch (Exception ex)
        {
            Diagnose.Log($"lcd {Device.Id}: sender thread died: {ex}");
        }
        finally
        {
            link?.Dispose();
        }
    }

    /// <summary>from → to by t (0..1), per channel.</summary>
    private static uint[] Blend(uint[] from, uint[] to, double t)
    {
        var w = (uint)(t * 256);
        var v = 256 - w;
        var mixed = new uint[to.Length];
        for (int i = 0; i < mixed.Length; i++)
        {
            uint a = from[i], b = to[i];
            mixed[i] = ((((a & 0xFF00FF) * v + (b & 0xFF00FF) * w) >> 8) & 0xFF00FF)
                     | ((((a & 0x00FF00) * v + (b & 0x00FF00) * w) >> 8) & 0x00FF00);
        }
        return mixed;
    }

    private static void Dim(uint[] pixels, int percent)
    {
        var k = (uint)(percent * 256 / 100);
        for (int i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            pixels[i] = (((p & 0xFF00FF) * k >> 8) & 0xFF00FF) | (((p & 0x00FF00) * k >> 8) & 0x00FF00);
        }
    }

    private byte[]? Encode(uint[] pixels, bool motion, bool upsideDown, ref long lastDumpMs)
    {
        // A 180° turn of a top-down image is the same pixels in reverse order.
        if (upsideDown) Array.Reverse(pixels);
        var quality = motion ? MotionJpegQuality : JpegQuality;
        var jpeg = JpegEncoder.Encode(pixels, Width, Height, quality);
        while (jpeg is { Length: >= MaxJpegBytes } && quality > 30)
            jpeg = JpegEncoder.Encode(pixels, Width, Height, quality -= 20);

        // The panel can't be screenshotted, so --diagnose keeps an upright copy of what it
        // shows. Motion frames at most once a second, not dozens.
        if (jpeg is not null && Diagnose.IsEnabled && (!motion || Environment.TickCount64 - lastDumpMs >= 1000))
        {
            lastDumpMs = Environment.TickCount64;
            if (upsideDown) Array.Reverse(pixels);
            var copy = upsideDown ? JpegEncoder.Encode(pixels, Width, Height, quality) : jpeg;
            try
            {
                if (copy is not null)
                    File.WriteAllBytes(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lcd-hub-lcd-{Width}x{Height}.jpg"), copy);
            }
            catch (IOException) { }
        }
        return jpeg;
    }

    private static unsafe string[] InterfacePaths(Guid cls)
    {
        if (LcdNative.CM_Get_Device_Interface_List_SizeW(out var len, ref cls, IntPtr.Zero, 0) != 0 || len <= 1)
            return [];
        var buf = new char[len];
        fixed (char* p = buf)
            if (LcdNative.CM_Get_Device_Interface_ListW(ref cls, IntPtr.Zero, p, len, 0) != 0) return [];
        return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>An open, handshaken connection to a panel, speaking its wire's protocol.</summary>
    private abstract class Link : IDisposable
    {
        /// <summary>Whether the panel is mounted so that pictures must be sent turned 180°.</summary>
        public bool UpsideDown { get; protected set; }

        /// <summary>Wraps a JPEG in this wire's framing; the result can be resent as is.</summary>
        public abstract byte[] Frame(byte[] jpeg);

        /// <summary>False once the connection is broken.</summary>
        public abstract bool Write(byte[] frame);

        public abstract void Dispose();
    }

    /// <summary>
    /// 0416:5302 over HID: a 20-byte picture header and the JPEG, in 512-byte reports. Opened
    /// for overlapped I/O, so every read/write can time out.
    /// </summary>
    private sealed class HidLink : Link
    {
        private const int ReportLength = 512;
        private const byte PanelId1280x480 = 128;
        private static readonly byte[] Magic = { 0xDA, 0xDB, 0xDC, 0xDD };

        private readonly IntPtr _handle;
        private readonly EventWaitHandle _event = new(false, EventResetMode.ManualReset);
        private readonly byte[] _outBuf;
        private readonly int _inLen;

        private HidLink(IntPtr handle, int outLen, int inLen)
        {
            _handle = handle;
            _outBuf = new byte[outLen];
            _inLen = inLen;
        }

        public static HidLink? Connect(string path)
        {
            var h = LcdNative.CreateFileW(path, LcdNative.GENERIC_READ | LcdNative.GENERIC_WRITE,
                LcdNative.FILE_SHARE_READ | LcdNative.FILE_SHARE_WRITE, IntPtr.Zero,
                LcdNative.OPEN_EXISTING, LcdNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (h == LcdNative.INVALID_HANDLE_VALUE)
            {
                // Most often TRCC holding the device.
                Diagnose.Log($"lcd: open failed ({Marshal.GetLastPInvokeError()}) for {path}");
                return null;
            }

            var caps = default(LcdNative.HIDP_CAPS);
            if (LcdNative.HidD_GetPreparsedData(h, out var pp))
            {
                LcdNative.HidP_GetCaps(pp, ref caps);
                LcdNative.HidD_FreePreparsedData(pp);
            }
            // Windows prefixes every report with its 1-byte report id.
            if (caps.OutputReportByteLength != ReportLength + 1 || caps.InputReportByteLength < 7)
            {
                Diagnose.Log($"lcd: unexpected report sizes out={caps.OutputReportByteLength} in={caps.InputReportByteLength}");
                LcdNative.CloseHandle(h);
                return null;
            }
            var link = new HidLink(h, caps.OutputReportByteLength, caps.InputReportByteLength);

            var init = new byte[ReportLength];
            Magic.CopyTo(init, 0);
            init[12] = 0x01;
            var resp = link.WriteReport(init) ? link.Read(2000) : null;
            if (resp is null || resp.Length < 6 || !resp.AsSpan(0, 4).SequenceEqual(Magic))
            {
                Diagnose.Log($"lcd: handshake failed ({(resp is null ? "no reply" : Convert.ToHexString(resp))})");
                link.Dispose();
                return null;
            }
            if (resp[5] != PanelId1280x480)
            {
                Diagnose.Log($"lcd: unsupported panel PM={resp[5]} SUB={resp[4]}");
                link.Dispose();
                return null;
            }
            Diagnose.Log($"lcd: connected PM={resp[5]} SUB={resp[4]}");
            return link;
        }

        public override byte[] Frame(byte[] jpeg)
        {
            var len = 20 + jpeg.Length;
            var frame = new byte[(len + ReportLength - 1) / ReportLength * ReportLength];
            Magic.CopyTo(frame, 0);
            frame[4] = 0x02; // picture command; [6] = 0 → JPEG payload
            BitConverter.TryWriteBytes(frame.AsSpan(8), (ushort)1280);
            BitConverter.TryWriteBytes(frame.AsSpan(10), (ushort)480);
            frame[12] = 0x02;
            BitConverter.TryWriteBytes(frame.AsSpan(16), jpeg.Length);
            jpeg.CopyTo(frame, 20);
            return frame;
        }

        public override bool Write(byte[] frame)
        {
            for (int off = 0; off < frame.Length; off += ReportLength)
                if (!WriteReport(frame.AsSpan(off, ReportLength))) return false;
            return true;
        }

        private bool WriteReport(ReadOnlySpan<byte> report)
        {
            _outBuf[0] = 0;
            report.CopyTo(_outBuf.AsSpan(1));
            return Transfer(_outBuf, write: true, 1000) >= ReportLength;
        }

        private byte[]? Read(int timeoutMs)
        {
            var buf = new byte[_inLen];
            var n = Transfer(buf, write: false, timeoutMs);
            return n > 1 ? buf[1..n] : null;
        }

        private unsafe int Transfer(byte[] buf, bool write, int timeoutMs)
        {
            _event.Reset();
            var ov = new NativeOverlapped { EventHandle = _event.SafeWaitHandle.DangerousGetHandle() };
            fixed (byte* p = buf)
            {
                bool ok = write
                    ? LcdNative.WriteFile(_handle, p, buf.Length, out _, &ov)
                    : LcdNative.ReadFile(_handle, p, buf.Length, out _, &ov);
                if (!ok && Marshal.GetLastPInvokeError() != LcdNative.ERROR_IO_PENDING) return -1;
                if (!_event.WaitOne(timeoutMs))
                {
                    LcdNative.CancelIoEx(_handle, &ov);
                    LcdNative.GetOverlappedResult(_handle, &ov, out _, true);
                    return -1;
                }
                return LcdNative.GetOverlappedResult(_handle, &ov, out var n, false) ? n : -1;
            }
        }

        public override void Dispose()
        {
            LcdNative.CloseHandle(_handle);
            _event.Dispose();
        }
    }

    /// <summary>
    /// 0416:5408 over USB bulk: the JPEG in 512-byte chunks (16-byte header + 496 data),
    /// chunk count padded to a multiple of 4, written 4 KB at a time, then a 512-byte ACK
    /// read. The ACK only comes once the firmware has taken the frame, which is what paces
    /// it at ~24 fps.
    /// </summary>
    private sealed unsafe class LyLink : Link
    {
        private const int ChunkSize = 512, ChunkHeader = 16, ChunkData = 496, UsbWrite = 4096;
        private const uint TimeoutMs = 1000, DrainTimeoutMs = 100;

        private readonly IntPtr _file, _usb;
        private readonly byte _outPipe, _inPipe;

        private LyLink(IntPtr file, IntPtr usb, byte outPipe, byte inPipe) =>
            (_file, _usb, _outPipe, _inPipe) = (file, usb, outPipe, inPipe);

        public static LyLink? Connect(string path)
        {
            var file = LcdNative.CreateFileW(path, LcdNative.GENERIC_READ | LcdNative.GENERIC_WRITE,
                LcdNative.FILE_SHARE_READ | LcdNative.FILE_SHARE_WRITE, IntPtr.Zero,
                LcdNative.OPEN_EXISTING, LcdNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (file == LcdNative.INVALID_HANDLE_VALUE)
            {
                // WinUSB allows one opener, so most often TRCC holding the device.
                Diagnose.Log($"lcd: open failed ({Marshal.GetLastPInvokeError()}) for {path}");
                return null;
            }
            if (!LcdNative.WinUsb_Initialize(file, out var usb))
            {
                Diagnose.Log($"lcd: WinUsb_Initialize failed ({Marshal.GetLastPInvokeError()})");
                LcdNative.CloseHandle(file);
                return null;
            }

            // trcc-linux writes to endpoint 0x01, but at least one unit takes 0x09; ask.
            byte outPipe = 0, inPipe = 0;
            if (LcdNative.WinUsb_QueryInterfaceSettings(usb, 0, out var iface))
                for (byte i = 0; i < iface.NumEndpoints; i++)
                    if (LcdNative.WinUsb_QueryPipe(usb, 0, i, out var pipe) && pipe.PipeType == LcdNative.UsbdPipeTypeBulk)
                    {
                        if ((pipe.PipeId & 0x80) != 0) inPipe = pipe.PipeId;
                        else outPipe = pipe.PipeId;
                    }
            if (outPipe == 0 || inPipe == 0)
            {
                Diagnose.Log("lcd: no bulk endpoints");
                LcdNative.WinUsb_Free(usb);
                LcdNative.CloseHandle(file);
                return null;
            }
            var link = new LyLink(file, usb, outPipe, inPipe);
            link.SetTimeout(outPipe, TimeoutMs);
            link.Drain();

            var resp = link.Hello();
            if (resp is null)
            {
                link.ResetPipes();
                resp = link.Hello();
                Diagnose.Log(resp is null ? "lcd: no reply, even after resetting the pipes" : "lcd: answered once the pipes were reset");
            }
            if (resp is null || resp.Length < 37 || resp[0] != 3 || resp[1] != 0xFF || resp[8] != 1)
            {
                Diagnose.Log($"lcd: handshake failed ({(resp is null ? "no reply" : Convert.ToHexString(resp.AsSpan(0, Math.Min(40, resp.Length))))})");
                link.Dispose();
                return null;
            }
            // PM = 64 + resp[20], with ≤ 3 read as 1. SUB = resp[22] + 1.
            var pm = 64 + (resp[20] <= 3 ? 1 : resp[20]);
            var sub = resp[22] + 1;
            (int, int)? size = pm switch { 65 or 66 => (1920, 462), 69 => (1920, 440), _ => null };
            if (size is not var (width, height))
            {
                Diagnose.Log($"lcd: unsupported panel PM={pm} SUB={sub}");
                link.Dispose();
                return null;
            }
            Diagnose.Log($"lcd: connected PM={pm} SUB={sub} {width}x{height} out=0x{outPipe:X2}");
            (link.Width, link.Height) = (width, height);
            // TRCC sends both sizes turned 180° except at SUB 2–4.
            link.UpsideDown = sub is not (2 or 3 or 4);
            return link;
        }

        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>
        /// Reads off replies nobody collected. The firmware accepts nothing more until its last
        /// reply is read, and one is left behind whenever a sender stops between a frame and its
        /// ACK — killed, or our ACK read timing out — which otherwise locks it out for good.
        /// </summary>
        private void Drain()
        {
            SetTimeout(_inPipe, DrainTimeoutMs);
            var stale = 0;
            while (stale < 8 && ReadAck() is not null) stale++;
            SetTimeout(_inPipe, TimeoutMs);
            if (stale > 0) Diagnose.Log($"lcd: drained {stale} stale repl{(stale == 1 ? "y" : "ies")}");
        }

        private byte[]? Hello()
        {
            var hello = new byte[2048];
            hello[0] = 0x02; hello[1] = 0xFF; hello[8] = 0x01;
            return WritePipe(hello) ? ReadAck() : null;
        }

        /// <summary>
        /// The most that can be reset without admin rights. A transfer cut off midway can leave
        /// the two ends disagreeing on an endpoint's halt or data toggle, and the firmware then
        /// drops whatever comes without a word. Resetting a pipe clears both, here and on the
        /// device (CLEAR_FEATURE ENDPOINT_HALT). A firmware that has itself locked up still needs
        /// a replug.
        /// </summary>
        private void ResetPipes()
        {
            foreach (var pipe in (ReadOnlySpan<byte>)[_outPipe, _inPipe])
            {
                LcdNative.WinUsb_AbortPipe(_usb, pipe);
                LcdNative.WinUsb_ResetPipe(_usb, pipe);
            }
            Drain();
        }

        private void SetTimeout(byte pipe, uint ms) =>
            LcdNative.WinUsb_SetPipePolicy(_usb, pipe, LcdNative.PIPE_TRANSFER_TIMEOUT, sizeof(uint), ref ms);

        public override byte[] Frame(byte[] jpeg)
        {
            var total = jpeg.Length;
            // One more than whole chunks, even when the last is then empty, as TRCC does.
            var chunks = total / ChunkData + 1;
            var frame = new byte[(chunks + 3) / 4 * 4 * ChunkSize];
            for (int i = 0; i < chunks; i++)
            {
                var o = i * ChunkSize;
                var dataLen = i == chunks - 1 ? total % ChunkData : ChunkData;
                frame[o] = 0x01;
                frame[o + 1] = 0xFF;
                BitConverter.TryWriteBytes(frame.AsSpan(o + 2), total);
                BitConverter.TryWriteBytes(frame.AsSpan(o + 6), (ushort)dataLen);
                frame[o + 8] = 0x01;
                BitConverter.TryWriteBytes(frame.AsSpan(o + 9), (ushort)chunks);
                BitConverter.TryWriteBytes(frame.AsSpan(o + 11), (ushort)i);
                jpeg.AsSpan(i * ChunkData, dataLen).CopyTo(frame.AsSpan(o + ChunkHeader));
            }
            return frame;
        }

        public override bool Write(byte[] frame)
        {
            for (int off = 0; off < frame.Length; off += UsbWrite)
                if (!WritePipe(frame.AsSpan(off, Math.Min(UsbWrite, frame.Length - off)))) return false;
            return ReadAck() is not null;
        }

        private bool WritePipe(ReadOnlySpan<byte> data)
        {
            fixed (byte* p = data)
                return LcdNative.WinUsb_WritePipe(_usb, _outPipe, p, (uint)data.Length, out var n, IntPtr.Zero) && n == data.Length;
        }

        private byte[]? ReadAck()
        {
            var buf = new byte[512];
            fixed (byte* p = buf)
                return LcdNative.WinUsb_ReadPipe(_usb, _inPipe, p, (uint)buf.Length, out var n, IntPtr.Zero) ? buf[..(int)n] : null;
        }

        public override void Dispose()
        {
            LcdNative.WinUsb_Free(_usb);
            LcdNative.CloseHandle(_file);
        }
    }
}

/// <summary>BGRX pixels → JPEG bytes via the GDI+ flat API (no COM interop, AOT-safe).</summary>
internal static class JpegEncoder
{
    private static readonly Guid JpegClsid = new("557CF401-1A04-11D3-9A73-0000F81EF32E");
    private static readonly Guid QualityParam = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");
    private const int PixelFormat32bppRGB = 0x00022009;
    private const uint EncoderParameterValueTypeLong = 4;

    private static readonly object _startupGate = new();
    private static IntPtr _token;

    /// <summary>Thread-safe; each panel encodes on its own thread.</summary>
    public static unsafe byte[]? Encode(uint[] pixels, int width, int height, long quality)
    {
        lock (_startupGate)
        {
            if (_token == IntPtr.Zero)
            {
                var input = new LcdNative.GdiplusStartupInput { GdiplusVersion = 1 };
                if (LcdNative.GdiplusStartup(out _token, ref input, IntPtr.Zero) != 0) return null;
            }
        }

        IntPtr bitmap = IntPtr.Zero, stream = IntPtr.Zero;
        try
        {
            fixed (uint* scan0 = pixels)
            {
                if (LcdNative.GdipCreateBitmapFromScan0(width, height, width * 4, PixelFormat32bppRGB,
                        (IntPtr)scan0, out bitmap) != 0) return null;
                if (LcdNative.CreateStreamOnHGlobal(IntPtr.Zero, true, out stream) != 0) return null;

                var q = (uint)quality;
                var ps = new LcdNative.EncoderParameters
                {
                    Count = 1,
                    Param = new LcdNative.EncoderParameter
                    {
                        Guid = QualityParam,
                        NumberOfValues = 1,
                        Type = EncoderParameterValueTypeLong,
                        Value = (IntPtr)(&q),
                    },
                };
                var clsid = JpegClsid;
                if (LcdNative.GdipSaveImageToStream(bitmap, stream, ref clsid, (IntPtr)(&ps)) != 0) return null;
            }

            // The HGLOBAL can be larger than what was written; the stream position is the true length.
            ulong size;
            var seek = (delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)(*(IntPtr**)stream)[5];
            if (seek(stream, 0, 1 /* STREAM_SEEK_CUR */, &size) != 0) return null;
            if (LcdNative.GetHGlobalFromStream(stream, out var hglobal) != 0) return null;
            var mem = LcdNative.GlobalLock(hglobal);
            if (mem == IntPtr.Zero) return null;
            try { return new ReadOnlySpan<byte>((void*)mem, (int)size).ToArray(); }
            finally { LcdNative.GlobalUnlock(hglobal); }
        }
        finally
        {
            if (bitmap != IntPtr.Zero) LcdNative.GdipDisposeImage(bitmap);
            if (stream != IntPtr.Zero) Marshal.Release(stream);
        }
    }
}

internal static unsafe partial class LcdNative
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 1;
    public const uint FILE_SHARE_WRITE = 2;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const int ERROR_IO_PENDING = 997;
    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    public const uint PIPE_TRANSFER_TIMEOUT = 0x03;
    public const int UsbdPipeTypeBulk = 2;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct USB_INTERFACE_DESCRIPTOR
    {
        public byte Length, DescriptorType, InterfaceNumber, AlternateSetting, NumEndpoints,
            InterfaceClass, InterfaceSubClass, InterfaceProtocol, Interface;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINUSB_PIPE_INFORMATION
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public fixed ushort Counts[10];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EncoderParameter
    {
        public Guid Guid;
        public uint NumberOfValues;
        public uint Type;
        public IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EncoderParameters
    {
        public uint Count;
        public EncoderParameter Param;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(IntPtr h, byte* buf, int len, out int written, NativeOverlapped* ov);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(IntPtr h, byte* buf, int len, out int read, NativeOverlapped* ov);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetOverlappedResult(IntPtr h, NativeOverlapped* ov, out int transferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CancelIoEx(IntPtr h, NativeOverlapped* ov);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(IntPtr h);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GlobalLock(IntPtr h);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalUnlock(IntPtr h);

    [LibraryImport("hid.dll")]
    public static partial void HidD_GetHidGuid(out Guid guid);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool HidD_GetPreparsedData(IntPtr h, out IntPtr preparsed);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool HidD_FreePreparsedData(IntPtr preparsed);

    [LibraryImport("hid.dll")]
    public static partial int HidP_GetCaps(IntPtr preparsed, ref HIDP_CAPS caps);

    [LibraryImport("cfgmgr32.dll")]
    public static partial int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid cls, IntPtr deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    public static partial int CM_Get_Device_Interface_ListW(ref Guid cls, IntPtr deviceId, char* buf, int len, uint flags);

    [LibraryImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_Initialize(IntPtr device, out IntPtr iface);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_Free(IntPtr iface);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_QueryInterfaceSettings(IntPtr iface, byte altIndex, out USB_INTERFACE_DESCRIPTOR descriptor);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_QueryPipe(IntPtr iface, byte altIndex, byte pipeIndex, out WINUSB_PIPE_INFORMATION info);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_SetPipePolicy(IntPtr iface, byte pipeId, uint policy, uint length, ref uint value);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_WritePipe(IntPtr iface, byte pipeId, byte* buf, uint len, out uint transferred, IntPtr overlapped);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_ReadPipe(IntPtr iface, byte pipeId, byte* buf, uint len, out uint transferred, IntPtr overlapped);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_AbortPipe(IntPtr iface, byte pipeId);

    [LibraryImport("winusb.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WinUsb_ResetPipe(IntPtr iface, byte pipeId);

    [LibraryImport("gdiplus.dll")]
    public static partial int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);

    [LibraryImport("gdiplus.dll")]
    public static partial int GdipCreateBitmapFromScan0(int w, int h, int stride, int format, IntPtr scan0, out IntPtr bitmap);

    [LibraryImport("gdiplus.dll")]
    public static partial int GdipSaveImageToStream(IntPtr image, IntPtr stream, ref Guid clsid, IntPtr encoderParams);

    [LibraryImport("gdiplus.dll")]
    public static partial int GdipDisposeImage(IntPtr image);

    [LibraryImport("ole32.dll")]
    public static partial int CreateStreamOnHGlobal(IntPtr hGlobal, [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease, out IntPtr stream);

    [LibraryImport("ole32.dll")]
    public static partial int GetHGlobalFromStream(IntPtr stream, out IntPtr hGlobal);
}
