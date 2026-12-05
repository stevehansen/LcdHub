// LCD Hub producer client. This one file is the whole contract with the hub: copy it into
// an app that wants to put pictures on the USB LCDs (or <Compile Include> it from a
// checkout of LcdHub), and the hub compiles the same file for its side of the wire.
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;

namespace LcdHub.Client;

/// <summary>A panel the hub drives. Frames for it must be exactly Width×Height.</summary>
public sealed record LcdHubPanel(string Id, int Width, int Height);

/// <summary>
/// The look the hub asks every producer to share, so pictures don't jar when the panel rotates
/// from one to the next. Colours are 0x00RRGGBB, as in a frame's pixels.
/// </summary>
public sealed record LcdHubStyle(bool Light, uint Background, uint Text, uint Accent)
{
    /// <summary>Until the hub says otherwise (or for good, from a hub too old to say).</summary>
    public static readonly LcdHubStyle Default = new(false, 0x141414, 0xE6E6E6, 0x3B82F6);
}

/// <summary>Whether a producer's frame for a panel is worth drawing now.</summary>
public enum LcdHubVisibility : byte
{
    /// <summary>Not on screen nor up next: the hub keeps the last frame; skip drawing unless alerting.</summary>
    Hidden,
    /// <summary>Up next, or the hub has no frame from this producer yet: keep it fresh.</summary>
    Next,
    /// <summary>On the panel now.</summary>
    Shown,
}

/// <summary>How a status item is marked in the hub's status strips; worse sorts first.</summary>
public enum LcdHubStatusLevel : byte
{
    Info,
    Warn,
    Bad,
}

/// <summary>
/// Connects a producer to the LCD Hub and keeps it connected: retries while the hub isn't
/// running, reconnects when it restarts. The producer draws a finished frame per panel and
/// hands it to <see cref="Send"/>; the hub decides when it is on screen — rotating it with
/// other producers' frames, or straight away while <c>alert</c> is set.
/// <para>
/// Whenever the panel list changes, connecting and reconnecting included,
/// <see cref="PanelsChanged"/> fires and the hub has forgotten every frame this producer
/// sent before, so the handler should redraw for every panel. It runs on the client's own
/// thread. Sending never blocks on the hub: only the newest frame per panel is kept, and
/// frames sent while disconnected are dropped.
/// </para>
/// <para>
/// Optional, to fit in and save work: draw in <see cref="Style"/>'s colours, and skip drawing
/// a panel while <see cref="Visibility"/> says Hidden, except to raise an alert. Both
/// change events also run on the client's thread.
/// </para>
/// </summary>
public sealed class LcdHubClient : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly object _gate = new();
    // Keyed by panel and toast, so a toast doesn't replace the frame it shows over.
    private readonly Dictionary<(string PanelId, bool Toast), (uint[] Pixels, bool Alert, uint LifetimeMs)> _pending = new();
    // Status items by key, kept to send again on every (re)connect; ExpiresAt is TickCount64 or 0.
    private readonly Dictionary<string, (string Text, LcdHubStatusLevel Level, uint? Color, long ExpiresAt)> _statuses = new();
    private readonly HashSet<string> _statusesDue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private IReadOnlyList<LcdHubPanel> _panels = [];
    private readonly Dictionary<string, LcdHubVisibility> _visibility = new();
    private LcdHubStyle _style = LcdHubStyle.Default;
    // Arrays handed back by sending, for Rent; filled only once the producer has rented.
    private const int PoolLimit = 6;
    private readonly List<uint[]> _pool = [];
    private bool _pooling;

    /// <param name="name">Shown in the hub's menu and remembered there, so keep it stable.</param>
    public LcdHubClient(string name)
    {
        _name = name;
        _thread = new Thread(Run) { IsBackground = true, Name = "LcdHubClient" };
        _thread.Start();
    }

    /// <summary>Fires on the client's thread with the panels now attached; empty while disconnected.</summary>
    public event Action<IReadOnlyList<LcdHubPanel>>? PanelsChanged;

    public IReadOnlyList<LcdHubPanel> Panels
    {
        get { lock (_gate) return _panels; }
    }

    /// <summary>Fires on the client's thread when the hub's style changes.</summary>
    public event Action<LcdHubStyle>? StyleChanged;

    public LcdHubStyle Style
    {
        get { lock (_gate) return _style; }
    }

    /// <summary>Fires on the client's thread when a panel's <see cref="Visibility"/> changes.</summary>
    public event Action<string, LcdHubVisibility>? VisibilityChanged;

    /// <summary>Next until the hub says otherwise, so a hub too old to say gets every frame.</summary>
    public LcdHubVisibility Visibility(string panelId)
    {
        lock (_gate) return _visibility.GetValueOrDefault(panelId, LcdHubVisibility.Next);
    }

    /// <summary>
    /// Queues a top-down BGRX frame for a panel; takes ownership of the array, which
    /// <see cref="Rent"/> may hand out again once it is sent, so don't touch it after. While
    /// <paramref name="alert"/> is set the hub shows this frame in preference to rotating;
    /// send a frame without it to stand down. With <paramref name="validFor"/> the hub drops
    /// the frame once that has passed without a newer one, as if <see cref="Clear"/>ed, so a
    /// producer that hangs doesn't leave an old picture in the rotation.
    /// </summary>
    public void Send(string panelId, uint[] pixels, bool alert = false, TimeSpan? validFor = null) =>
        Queue(panelId, false, pixels, alert, validFor ?? TimeSpan.Zero);

    /// <summary>
    /// Shows a frame on a panel straight away, over the rotation, a pinned app and a video, for
    /// <paramref name="duration"/>; alerts still come first. The producer's ordinary frame, if
    /// any, is kept and rotates again afterwards. Needs a v3 hub; an older one ignores it.
    /// </summary>
    public void Toast(string panelId, uint[] pixels, TimeSpan duration) =>
        Queue(panelId, true, pixels, false, duration > TimeSpan.Zero ? duration : TimeSpan.FromSeconds(5));

    private void Queue(string panelId, bool toast, uint[] pixels, bool alert, TimeSpan lifetime)
    {
        lock (_gate)
        {
            if (_panels.Count == 0) return;
            // Only the newest frame per panel is sent; the one it replaces is free again.
            if (_pending.TryGetValue((panelId, toast), out var replaced)) ReturnLocked(replaced.Pixels);
            _pending[(panelId, toast)] = (pixels, alert, (uint)Math.Clamp(lifetime.TotalMilliseconds, 0, uint.MaxValue));
        }
        _wake.Set();
    }

    /// <summary>
    /// A frame array for a panel of this size, recycled from frames already sent when one is
    /// free, so a producer sending many frames a second doesn't allocate a new one each time.
    /// Its old contents are left in place: draw every pixel. Optional; <see cref="Send"/> takes
    /// any array.
    /// </summary>
    public uint[] Rent(int width, int height)
    {
        var length = width * height;
        lock (_gate)
        {
            _pooling = true;
            for (var i = 0; i < _pool.Count; i++)
            {
                if (_pool[i].Length != length) continue;
                var pixels = _pool[i];
                _pool.RemoveAt(i);
                return pixels;
            }
        }
        return new uint[length];
    }

    private void Return(uint[] pixels)
    {
        lock (_gate) ReturnLocked(pixels);
    }

    private void ReturnLocked(uint[] pixels)
    {
        // Only for a producer that rents, and a few at most: one being drawn, one queued, one spare per panel.
        if (!_pooling || pixels.Length == 0) return;
        if (_pool.Count >= PoolLimit) _pool.RemoveAt(0);
        _pool.Add(pixels);
    }

    /// <summary>
    /// Takes this producer's frame off a panel until the next <see cref="Send"/>, so it drops
    /// out of the rotation (and stands down any alert) without disconnecting.
    /// </summary>
    public void Clear(string panelId) => Send(panelId, []);

    /// <summary>
    /// Puts a short line in the hub's status strips, on every panel that has one, until it is
    /// set again under the same <paramref name="key"/>, cleared, its <paramref name="validFor"/>
    /// runs out, or this producer goes. Unlike frames it may be set while disconnected, and is
    /// sent again on every reconnect. <paramref name="color"/> (0x00RRGGBB) replaces the
    /// level's mark colour. Needs a v4 hub; an older one ignores it.
    /// </summary>
    public void SetStatus(string key, string text, LcdHubStatusLevel level = LcdHubStatusLevel.Info,
        TimeSpan? validFor = null, uint? color = null)
    {
        // Here rather than when it's sent later on the Run thread, where it would end the process.
        if (Encoding.UTF8.GetByteCount(key) > ushort.MaxValue || Encoding.UTF8.GetByteCount(text) > ushort.MaxValue)
            throw new ArgumentException("status key or text over 65535 UTF-8 bytes");
        lock (_gate)
        {
            if (text.Length == 0) _statuses.Remove(key);
            else _statuses[key] = (text, level, color,
                validFor is { } v && v > TimeSpan.Zero ? Environment.TickCount64 + (long)Math.Min(v.TotalMilliseconds, uint.MaxValue) : 0);
            _statusesDue.Add(key);
        }
        _wake.Set();
    }

    /// <summary>Takes a status item out of the hub's status strips.</summary>
    public void ClearStatus(string key) => SetStatus(key, "");

    public void Dispose()
    {
        _stop.Cancel();
        _wake.Set();
        if (_thread.Join(2000))
        {
            _wake.Dispose();
            _stop.Dispose();
        }
    }

    private void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            Thread? reader = null;
            try
            {
                using var pipe = new NamedPipeClientStream(".", LcdHubWire.PipeName, PipeDirection.InOut, LcdHubWire.PipeOptions);
                // Cancellable, so Dispose doesn't wait out the timeout while the hub is down.
                pipe.ConnectAsync(1000, _stop.Token).GetAwaiter().GetResult();
                LcdHubWire.Write(pipe, LcdHubWire.Hello(_name));
                lock (_gate) _statusesDue.UnionWith(_statuses.Keys);
                _wake.Set();
                reader = new Thread(() => ReadPanels(pipe)) { IsBackground = true, Name = "LcdHubClient reader" };
                reader.Start();
                // The reader is first to see the hub go: IsConnected only turns false on a failed
                // write, and a producer with nothing new to send wouldn't write for a long time.
                while (reader.IsAlive && !_stop.IsCancellationRequested)
                {
                    _wake.WaitOne(1000);
                    List<KeyValuePair<(string PanelId, bool Toast), (uint[] Pixels, bool Alert, uint LifetimeMs)>> frames;
                    List<byte[]> statuses;
                    lock (_gate)
                    {
                        if (_pending.Count == 0 && _statusesDue.Count == 0) continue;
                        frames = _pending.ToList();
                        statuses = new List<byte[]>(_statusesDue.Count);
                        _pending.Clear();
                        var now = Environment.TickCount64;
                        foreach (var key in _statusesDue)
                        {
                            if (_statuses.TryGetValue(key, out var s) && s.ExpiresAt != 0 && s.ExpiresAt <= now) _statuses.Remove(key);
                            statuses.Add(_statuses.TryGetValue(key, out s)
                                ? LcdHubWire.Status(key, s.Text, s.Level, s.Color, s.ExpiresAt == 0 ? 0 : (uint)Math.Clamp(s.ExpiresAt - now, 1, uint.MaxValue))
                                : LcdHubWire.Status(key, "", LcdHubStatusLevel.Info));
                        }
                        _statusesDue.Clear();
                    }
                    foreach (var message in statuses) LcdHubWire.Write(pipe, message);
                    foreach (var (key, f) in frames)
                    {
                        LcdHubWire.WriteFrame(pipe, key.PanelId, f.Alert, f.Pixels, key.Toast, f.LifetimeMs);
                        Return(f.Pixels);
                    }
                }
            }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { } // a hub run by another user
            catch (OperationCanceledException) { } // disposed while connecting
            reader?.Join(2000);
            SetPanels([]);
            _stop.Token.WaitHandle.WaitOne(RetryInterval);
        }
    }

    private void ReadPanels(Stream pipe)
    {
        try
        {
            // Types this client doesn't know are from a newer hub, and ignored.
            while (LcdHubWire.Read(pipe) is { } message)
            {
                if (message.Type == LcdHubWire.MsgPanels) SetPanels(LcdHubWire.ParsePanels(message.Body));
                else if (message.Type == LcdHubWire.MsgStyle) SetStyle(LcdHubWire.ParseStyle(message.Body));
                else if (message.Type == LcdHubWire.MsgVisibility) SetVisibility(LcdHubWire.ParseVisibility(message.Body));
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (ArgumentException) { } // a corrupt body (out of range included): drop the connection, as for IOException
        _wake.Set();
    }

    private void SetPanels(IReadOnlyList<LcdHubPanel> panels)
    {
        lock (_gate)
        {
            if (panels.Count == 0 && _panels.Count == 0) return;
            _panels = panels;
            foreach (var pending in _pending.Values) ReturnLocked(pending.Pixels);
            _pending.Clear();
            _visibility.Clear();
        }
        PanelsChanged?.Invoke(panels);
    }

    private void SetStyle(LcdHubStyle style)
    {
        lock (_gate)
        {
            if (style == _style) return;
            _style = style;
        }
        StyleChanged?.Invoke(style);
    }

    private void SetVisibility((string PanelId, LcdHubVisibility Visibility) v)
    {
        lock (_gate) _visibility[v.PanelId] = v.Visibility;
        VisibilityChanged?.Invoke(v.PanelId, v.Visibility);
    }
}

/// <summary>
/// The hub's wire format, on the per-user pipe <see cref="PipeName"/>. Every message is a
/// little-endian u32 length of what follows, a u8 type, then its body; strings are a u16
/// byte count and UTF-8.
/// <list type="bullet">
/// <item><see cref="MsgHello"/>, producer → hub, first: u16 version, string name.</item>
/// <item><see cref="MsgPanels"/>, hub → producer, after hello and on every change: u16
/// count, then per panel a string id, u16 width, u16 height.</item>
/// <item><see cref="MsgFrame"/>, producer → hub: string panel id, u8 flags (bit 0 alert,
/// bit 1 toast, bit 2 lifetime), with bit 2 a u32 lifetime in ms (v3), then the panel's
/// width×height u32 top-down BGRX pixels, or none to withdraw the frame. A frame with a
/// lifetime is dropped by the hub when it runs out; a toast always has one. A v2 hub drops a
/// frame with a lifetime as the wrong size, so it never shows a toast for good.</item>
/// <item><see cref="MsgStyle"/>, hub → producer, after hello and on every change (v2): u8
/// flags (bit 0 light), u32 background, u32 text, u32 accent.</item>
/// <item><see cref="MsgVisibility"/>, hub → producer, on every change (v2): string panel id,
/// u8 <see cref="LcdHubVisibility"/>. A Panels message resets every panel to Next.</item>
/// <item><see cref="MsgStatus"/>, producer → hub (v4): string key, string text, u8
/// <see cref="LcdHubStatusLevel"/>, u8 flags (bit 0 colour, bit 1 lifetime), with bit 0 a u32
/// 0x00RRGGBB colour, with bit 1 a u32 lifetime in ms. Empty text withdraws the item. Keys are
/// the producer's own; the hub drops its items when it goes.</item>
/// </list>
/// Additions never break a peer: each side ignores message types it doesn't know and bytes
/// after the fields it reads. <see cref="Version"/> says which messages a producer knows; only
/// a change an older peer would misread raises <see cref="MinVersion"/>, below which the hub
/// refuses a producer.
/// </summary>
public static class LcdHubWire
{
    public const string PipeName = "LcdHub";
    // Overlapped on both ends: each side reads on one thread while writing on another, and
    // a synchronous pipe handle makes the write wait for the pending read.
    public const PipeOptions PipeOptions = System.IO.Pipes.PipeOptions.CurrentUserOnly | System.IO.Pipes.PipeOptions.Asynchronous;
    public const ushort Version = 4, MinVersion = 1;
    public const byte MsgHello = 1, MsgPanels = 2, MsgFrame = 3, MsgStyle = 4, MsgVisibility = 5, MsgStatus = 6;
    private const byte FlagAlert = 1, FlagToast = 2, FlagLifetime = 4, FlagLight = 1;
    private const byte StatusColor = 1, StatusLifetime = 2;
    // A 1920×1080 frame with room to spare; anything bigger is a corrupt stream.
    private const int MaxMessageBytes = 16 << 20;

    public readonly record struct Message(byte Type, byte[] Body);

    public static byte[] Hello(string name)
    {
        var w = new Writer(MsgHello);
        w.U16(Version);
        w.Str(name);
        return w.Done();
    }

    public static byte[] Panels(IReadOnlyList<LcdHubPanel> panels)
    {
        var w = new Writer(MsgPanels);
        w.U16((ushort)panels.Count);
        foreach (var p in panels)
        {
            w.Str(p.Id);
            w.U16((ushort)p.Width);
            w.U16((ushort)p.Height);
        }
        return w.Done();
    }

    /// <param name="lifetimeMs">0 for a frame that stays until replaced.</param>
    public static byte[] Frame(string panelId, bool alert, uint[] pixels, bool toast = false, uint lifetimeMs = 0)
    {
        var ms = new MemoryStream();
        WriteFrame(ms, panelId, alert, pixels, toast, lifetimeMs);
        return ms.ToArray();
    }

    /// <summary>Writes a <see cref="Frame"/> message straight from the pixels, without copying
    /// them into a message buffer first.</summary>
    public static void WriteFrame(Stream stream, string panelId, bool alert, uint[] pixels, bool toast = false, uint lifetimeMs = 0)
    {
        var w = new Writer(MsgFrame);
        w.Str(panelId);
        w.U8((byte)((alert ? FlagAlert : 0) | (toast ? FlagToast : 0) | (lifetimeMs > 0 ? FlagLifetime : 0)));
        if (lifetimeMs > 0) w.U32(lifetimeMs);
        // BGRX in memory is already little-endian u32 on every Windows machine.
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan());
        stream.Write(w.Done(bytes.Length));
        stream.Write(bytes);
        stream.Flush();
    }

    public static byte[] Style(LcdHubStyle style)
    {
        var w = new Writer(MsgStyle);
        w.U8(style.Light ? FlagLight : (byte)0);
        w.U32(style.Background);
        w.U32(style.Text);
        w.U32(style.Accent);
        return w.Done();
    }

    public static byte[] Visibility(string panelId, LcdHubVisibility visibility)
    {
        var w = new Writer(MsgVisibility);
        w.Str(panelId);
        w.U8((byte)visibility);
        return w.Done();
    }

    /// <param name="lifetimeMs">0 for an item that stays until replaced.</param>
    public static byte[] Status(string key, string text, LcdHubStatusLevel level, uint? color = null, uint lifetimeMs = 0)
    {
        var w = new Writer(MsgStatus);
        w.Str(key);
        w.Str(text);
        w.U8((byte)level);
        w.U8((byte)((color is not null ? StatusColor : 0) | (lifetimeMs > 0 ? StatusLifetime : 0)));
        if (color is { } c) w.U32(c);
        if (lifetimeMs > 0) w.U32(lifetimeMs);
        return w.Done();
    }

    public readonly record struct StatusMessage(string Key, string Text, LcdHubStatusLevel Level, uint? Color, uint LifetimeMs);

    public static StatusMessage ParseStatus(byte[] body)
    {
        var r = new Reader(body);
        var (key, text, level, flags) = (r.Str(), r.Str(), (LcdHubStatusLevel)r.U8(), r.U8());
        uint? color = (flags & StatusColor) != 0 ? r.U32() : null;
        var lifetime = (flags & StatusLifetime) != 0 ? r.U32() : 0;
        return new StatusMessage(key, text, level, color, lifetime);
    }

    public static LcdHubStyle ParseStyle(byte[] body)
    {
        var r = new Reader(body);
        return new LcdHubStyle((r.U8() & FlagLight) != 0, r.U32(), r.U32(), r.U32());
    }

    public static (string PanelId, LcdHubVisibility Visibility) ParseVisibility(byte[] body)
    {
        var r = new Reader(body);
        return (r.Str(), (LcdHubVisibility)r.U8());
    }

    public static (ushort Version, string Name) ParseHello(byte[] body)
    {
        var r = new Reader(body);
        return (r.U16(), r.Str());
    }

    public static List<LcdHubPanel> ParsePanels(byte[] body)
    {
        var r = new Reader(body);
        var n = r.U16();
        // Each entry takes at least 6 bytes (empty id, width, height).
        if (n > (body.Length - 2) / 6) throw new IOException($"bad panel count {n}");
        var panels = new List<LcdHubPanel>(n);
        for (int i = 0; i < n; i++)
        {
            var panel = new LcdHubPanel(r.Str(), r.U16(), r.U16());
            // A panel no frame message could fill is a corrupt list; leaving it out keeps
            // producers from allocating width×height for it.
            if (panel.Width >= 1 && panel.Height >= 1 && (long)panel.Width * panel.Height <= MaxMessageBytes / 4) panels.Add(panel);
        }
        return panels;
    }

    public readonly record struct FrameMessage(string PanelId, bool Alert, bool Toast, uint LifetimeMs, uint[] Pixels);

    public static FrameMessage ParseFrame(byte[] body)
    {
        var r = new Reader(body);
        var id = r.Str();
        var flags = r.U8();
        var lifetime = (flags & FlagLifetime) != 0 ? r.U32() : 0;
        return new FrameMessage(id, (flags & FlagAlert) != 0, (flags & FlagToast) != 0, lifetime, r.Pixels());
    }

    public static void Write(Stream stream, byte[] message)
    {
        stream.Write(message);
        stream.Flush();
    }

    /// <summary>The next message, or null at a clean end of stream.</summary>
    public static Message? Read(Stream stream)
    {
        Span<byte> head = stackalloc byte[5];
        if (!ReadExactly(stream, head)) return null;
        var len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len < 1 || len > MaxMessageBytes) throw new IOException($"bad message length {len}");
        var body = new byte[len - 1];
        if (!ReadExactly(stream, body)) throw new IOException("truncated message");
        return new Message(head[4], body);
    }

    /// <summary>
    /// The hub's read: like <see cref="Read"/>, but a frame's pixels are read straight into the
    /// array the frame keeps, without a message buffer to copy them out of. Frame then holds
    /// the frame and Message has an empty body; otherwise Frame is null.
    /// </summary>
    public static (Message Message, FrameMessage? Frame)? ReadIncoming(Stream stream)
    {
        Span<byte> head = stackalloc byte[5];
        if (!ReadExactly(stream, head)) return null;
        var len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len < 1 || len > MaxMessageBytes) throw new IOException($"bad message length {len}");
        if (head[4] != MsgFrame)
        {
            var body = new byte[len - 1];
            if (!ReadExactly(stream, body)) throw new IOException("truncated message");
            return (new Message(head[4], body), null);
        }

        var left = len - 1;
        Span<byte> b = stackalloc byte[4];
        Take(stream, b[..2], ref left);
        var idBytes = new byte[BinaryPrimitives.ReadUInt16LittleEndian(b)];
        Take(stream, idBytes, ref left);
        Take(stream, b[..1], ref left);
        var flags = b[0];
        uint lifetime = 0;
        if ((flags & FlagLifetime) != 0)
        {
            Take(stream, b, ref left);
            lifetime = BinaryPrimitives.ReadUInt32LittleEndian(b);
        }
        if (left % 4 != 0) throw new IOException("ragged pixel data");
        var pixels = new uint[left / 4];
        Take(stream, System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()), ref left);
        var frame = new FrameMessage(Encoding.UTF8.GetString(idBytes), (flags & FlagAlert) != 0,
            (flags & FlagToast) != 0, lifetime, pixels);
        return (new Message(MsgFrame, []), frame);
    }

    /// <summary>Reads exactly <paramref name="buffer"/>, within the <paramref name="left"/> bytes the message has.</summary>
    private static void Take(Stream stream, Span<byte> buffer, ref int left)
    {
        if (buffer.Length > left) throw new IOException("truncated message");
        if (!ReadExactly(stream, buffer)) throw new IOException("truncated message");
        left -= buffer.Length;
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer[read..]);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new IOException("truncated message");
            }
            read += n;
        }
        return true;
    }

    private sealed class Writer
    {
        private readonly MemoryStream _ms;

        public Writer(byte type, int capacity = 256)
        {
            _ms = new MemoryStream(capacity);
            _ms.Write([0, 0, 0, 0, type]);
        }

        public void U8(byte v) => _ms.WriteByte(v);

        public void U16(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            _ms.Write(b);
        }

        public void U32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            _ms.Write(b);
        }

        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length > ushort.MaxValue) throw new ArgumentException("string too long", nameof(s));
            U16((ushort)bytes.Length);
            _ms.Write(bytes);
        }

        /// <param name="following">Bytes of the message written after these, e.g. pixels.</param>
        public byte[] Done(int following = 0)
        {
            var bytes = _ms.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length - 4 + following);
            return bytes;
        }
    }

    private ref struct Reader(byte[] body)
    {
        private int _pos;

        // Through a span like the others, so a short body throws ArgumentOutOfRangeException, which the hub's pipe thread catches.
        public byte U8() => body.AsSpan(_pos++, 1)[0];

        public ushort U16()
        {
            var v = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(_pos, 2));
            _pos += 2;
            return v;
        }

        public uint U32()
        {
            var v = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(_pos, 4));
            _pos += 4;
            return v;
        }

        public string Str()
        {
            var n = U16();
            var s = Encoding.UTF8.GetString(body, _pos, n);
            _pos += n;
            return s;
        }

        public uint[] Pixels()
        {
            var rest = body.AsSpan(_pos);
            if (rest.Length % 4 != 0) throw new IOException("ragged pixel data");
            var pixels = new uint[rest.Length / 4];
            rest.CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()));
            _pos = body.Length;
            return pixels;
        }
    }
}
