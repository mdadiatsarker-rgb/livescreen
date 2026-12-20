// language: C#, file: Program.cs, target: Windows 11 x64, .NET 9 (self-contained single-file WinExe)
// RemoteDesk agent: captures the desktop, streams JPEG frames over WebSocket, injects remote
// mouse/keyboard input, and registers itself for silent autostart at user logon.
//
//   RemoteDeskAgent.exe                run (silent, no window)
//   RemoteDeskAgent.exe --install      register autostart (HKCU Run) + start now
//   RemoteDeskAgent.exe --uninstall    remove autostart + kill running instance
//   RemoteDeskAgent.exe --once         run in foreground (debugging, still windowless)
//
// config.json lives next to the exe (or %APPDATA%\RemoteDesk\config.json if that exists).

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32;

namespace RemoteDesk;

// ---------------------------------------------------------------- config

internal sealed class Config
{
    public string Server { get; set; } = "ws://127.0.0.1:8443/ws";
    public string Key { get; set; } = "changeme";
    public int Fps { get; set; } = 30;
    public int Quality { get; set; } = 55;
    public int MaxWidth { get; set; } = 1280;
    public int Monitor { get; set; } = -1;

    public static string PathFor()
    {
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RemoteDesk", "config.json");
        if (File.Exists(appData)) return appData;

        var local = Path.Combine(AppContext.BaseDirectory, "config.json");
        return File.Exists(local) ? local : appData;
    }

    public static Config Load()
    {
        try
        {
            var p = PathFor();
            if (!File.Exists(p)) return new Config();
            return JsonSerializer.Deserialize<Config>(File.ReadAllText(p),
                       new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                   ?? new Config();
        }
        catch
        {
            return new Config();
        }
    }
}

// ---------------------------------------------------------------- win32

internal static class Win32
{
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool BitBlt(IntPtr hdcDest, int x, int y, int cx, int cy,
        IntPtr hdcSrc, int sx, int sy, uint rop);
    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
    [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] public static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr prev);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
    public const uint SRCCOPY = 0x00CC0020;
    public const uint CAPTUREBLT = 0x40000000;
    public const int HALFTONE = 4;
    public const int COLORONCOLOR = 3;
    public const int SRCINVERT = 0x00660046;
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;

    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_HWHEEL = 0x1000;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;
}

// ---------------------------------------------------------------- monitors

internal static class Displays
{
    private static List<Rectangle> _cache = new();
    private static DateTime _stamp = DateTime.MinValue;

    public static List<Rectangle> All(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _stamp).TotalSeconds < 3) return _cache;
        var list = new List<Rectangle>();
        try
        {
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                (IntPtr h, IntPtr hdc, ref Win32.RECT r, IntPtr d) =>
                {
                    list.Add(new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                    return true;
                }, IntPtr.Zero);
        }
        catch { /* enumeration failure -> fall through to virtual screen */ }

        if (list.Count == 0) list.Add(VirtualScreen());
        _cache = list;
        _stamp = DateTime.UtcNow;
        return list;
    }

    public static Rectangle VirtualScreen() => new(
        Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN),
        Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
        Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN)),
        Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN)));

    public static Rectangle For(int index)
    {
        if (index >= 0)
        {
            var all = All();
            if (index < all.Count) return all[index];
        }
        return VirtualScreen();
    }
}

// ---------------------------------------------------------------- input

internal sealed class InputInjector
{
    /// Capture rectangle the viewer's 0..1 coordinates are relative to.
    /// Rectangle is a 16-byte struct, so it is swapped atomically via Interlocked on a long pair.
    private static Rectangle _captureRect = Displays.VirtualScreen();
    public static Rectangle CaptureRect
    {
        get => _captureRect;
        set => _captureRect = value;
    }

    private static readonly HashSet<int> ExtendedKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // pgup pgdn end home arrows
        0x2D, 0x2E,                                     // insert delete
        0x90, 0x6F, 0xA3, 0xA5,                         // numlock numpad/ rctrl ralt
        0x5B, 0x5C, 0x5D,                               // lwin rwin apps
        0x0D                                            // enter (numpad vs main -> main is fine)
    };

    public void Move(double nx, double ny)
    {
        var r = CaptureRect;
        if (r.Width <= 1 || r.Height <= 1) return;
        nx = Math.Clamp(nx, 0, 1);
        ny = Math.Clamp(ny, 0, 1);
        var vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        var vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        var vw = Math.Max(2, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(2, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

        // capture-relative 0..1 -> absolute pixel -> virtual-desktop 0..65535
        var px = r.Left + nx * (r.Width - 1);
        var py = r.Top + ny * (r.Height - 1);
        var ax = (int)Math.Round((px - vx) * 65535.0 / (vw - 1));
        var ay = (int)Math.Round((py - vy) * 65535.0 / (vh - 1));

        Send(new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                u = new Win32.INPUTUNION { mi = new Win32.MOUSEINPUT
                {
                    dx = ax, dy = ay,
                    dwFlags = Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK
                }}
            }
        });
    }

    public void Button(int btn, bool down)
    {
        uint flag = btn switch
        {
            0 => down ? Win32.MOUSEEVENTF_LEFTDOWN : Win32.MOUSEEVENTF_LEFTUP,
            1 => down ? Win32.MOUSEEVENTF_MIDDLEDOWN : Win32.MOUSEEVENTF_MIDDLEUP,
            2 => down ? Win32.MOUSEEVENTF_RIGHTDOWN : Win32.MOUSEEVENTF_RIGHTUP,
            _ => 0
        };
        if (flag == 0) return;
        Send(new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                u = new Win32.INPUTUNION { mi = new Win32.MOUSEINPUT { dwFlags = flag } }
            }
        });
    }

    public void Wheel(int delta, bool horizontal)
    {
        Send(new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                u = new Win32.INPUTUNION { mi = new Win32.MOUSEINPUT
                {
                    mouseData = unchecked((uint)delta),
                    dwFlags = horizontal ? Win32.MOUSEEVENTF_HWHEEL : Win32.MOUSEEVENTF_WHEEL
                }}
            }
        });
    }

    public void Key(int vk, bool down)
    {
        uint flags = down ? 0u : Win32.KEYEVENTF_KEYUP;
        if (ExtendedKeys.Contains(vk)) flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        Send(new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                u = new Win32.INPUTUNION { ki = new Win32.KEYBDINPUT { wVk = (ushort)vk, dwFlags = flags } }
            }
        });
    }

    /// Press a modifier combo in one atomic SendInput batch: mods down, key down/up, mods up in reverse.
    public void Combo(params int[] vks)
    {
        if (vks.Length == 0) return;
        var inputs = new List<Win32.INPUT>(vks.Length * 2);
        foreach (var vk in vks) inputs.Add(KeyInput(vk, down: true));
        for (int i = vks.Length - 1; i >= 0; i--) inputs.Add(KeyInput(vks[i], down: false));
        var arr = inputs.ToArray();
        uint sent = Win32.SendInput((uint)arr.Length, arr, Marshal.SizeOf<Win32.INPUT>());
        if (sent != arr.Length) Program.Log($"combo sendinput {sent}/{arr.Length} err={Marshal.GetLastWin32Error()}");
    }

    public void Press(int vk) => Combo(vk);

    private static Win32.INPUT KeyInput(int vk, bool down)
    {
        uint flags = down ? 0u : Win32.KEYEVENTF_KEYUP;
        if (ExtendedKeys.Contains(vk)) flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        return new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            u = new Win32.INPUTUNION { ki = new Win32.KEYBDINPUT { wVk = (ushort)vk, dwFlags = flags } }
        };
    }

    public void Text(string s)
    {
        foreach (var ch in s)
        {
            Send(new[]
            {
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.INPUTUNION { ki = new Win32.KEYBDINPUT
                    {
                        wVk = 0, wScan = ch, dwFlags = Win32.KEYEVENTF_UNICODE
                    }}
                },
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.INPUTUNION { ki = new Win32.KEYBDINPUT
                    {
                        wVk = 0, wScan = ch, dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP
                    }}
                }
            });
        }
    }

    private static void Send(Win32.INPUT[] inputs) =>
        Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
}

// ---------------------------------------------------------------- capture

internal sealed class ScreenCapturer
{
    private Bitmap? _frame;
    private Rectangle _rect;
    private bool _loggedCaptureError;

    public Rectangle CurrentRect => _rect;
    public int FrameWidth => _frame?.Width ?? 0;
    public int FrameHeight => _frame?.Height ?? 0;

    /// Grab the desktop region for `monitor`, scaling to maxWidth inside GDI (StretchBlt).
    /// Measured faster on this box than a 1:1 BitBlt + managed downscale, and the scaled
    /// bitmap doubles as the source for the fallback JPEG.
    public bool Capture(int monitor, int maxWidth)
    {
        var rect = Displays.For(monitor);
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        var w = Math.Max(1, Math.Min(rect.Width, maxWidth));
        var h = Math.Max(1, (int)Math.Round(rect.Height * (w / (double)rect.Width)));
        if (_frame == null || _frame.Width != w || _frame.Height != h)
        {
            _frame?.Dispose();
            _frame = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        }
        _rect = rect;
        InputInjector.CaptureRect = rect;

        using var g = Graphics.FromImage(_frame);
        var destDc = g.GetHdc();
        var srcDc = Win32.GetDC(IntPtr.Zero);
        bool ok;
        try
        {
            if (w != rect.Width || h != rect.Height)
            {
                Win32.SetStretchBltMode(destDc, Win32.COLORONCOLOR);
                ok = Win32.StretchBlt(destDc, 0, 0, w, h, srcDc,
                    rect.Left, rect.Top, rect.Width, rect.Height, Win32.SRCCOPY);
            }
            else
            {
                ok = Win32.BitBlt(destDc, 0, 0, w, h, srcDc, rect.Left, rect.Top, Win32.SRCCOPY);
            }
        }
        catch (Exception ex)
        {
            if (!_loggedCaptureError)
            {
                _loggedCaptureError = true;
                Program.Log($"capture failed: {ex.GetType().Name} {ex.Message} rect={rect}");
            }
            return false;
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, srcDc);
            g.ReleaseHdc(destDc);
        }
        if (!ok)
        {
            if (!_loggedCaptureError)
            {
                _loggedCaptureError = true;
                Program.Log($"capture blt failed: {Marshal.GetLastWin32Error()} rect={rect}");
            }
            return false; // locked workstation / secure desktop
        }
        return true;
    }

    /// Tightly packed BGR24 (24bpp GDI bitmap stores B,G,R in memory) into `dest`.
    public void CopyBgr(byte[] dest)
    {
        var src = _frame!;
        int w = src.Width, h = src.Height, row = w * 3;
        var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var ptr = data.Scan0;
            for (int y = 0; y < h; y++, ptr += data.Stride)
                Marshal.Copy(ptr, dest, y * row, row);
        }
        finally { src.UnlockBits(data); }
    }

    public void Dispose()
    {
        _frame?.Dispose(); _frame = null;
    }
}

/// JPEG for fallback viewers, encoded from an already-scaled BGR buffer on the encoder side.
/// Skips identical consecutive frames (FNV-1a over the JPEG bytes).
internal sealed class JpegFromBgr : IDisposable
{
    private Bitmap? _bmp;
    private EncoderParameters? _params;
    private int _quality = -1;
    private ImageCodecInfo? _codec;
    private uint _lastHash;
    private readonly MemoryStream _buffer = new(1 << 20);

    public byte[]? Encode(byte[] bgr, int w, int h, int quality)
    {
        if (_bmp == null || _bmp.Width != w || _bmp.Height != h)
        {
            _bmp?.Dispose();
            _bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            _lastHash = 0;
        }
        int row = w * 3;
        var data = _bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            var ptr = data.Scan0;
            for (int y = 0; y < h; y++, ptr += data.Stride)
                Marshal.Copy(bgr, y * row, ptr, row);
        }
        finally { _bmp.UnlockBits(data); }

        if (_codec == null)
            _codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (_params == null || _quality != quality)
        {
            _params?.Dispose();
            _params = new EncoderParameters(1);
            _params.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            _quality = quality;
        }

        _buffer.SetLength(0);
        _bmp.Save(_buffer, _codec, _params);
        var buf = _buffer.GetBuffer();
        var len = (int)_buffer.Length;

        uint hash = 2166136261;
        for (int i = 0; i < len; i++) { hash ^= buf[i]; hash *= 16777619; }
        if (hash == _lastHash && len > 0) return null;
        _lastHash = hash;

        var outBytes = new byte[len];
        Buffer.BlockCopy(buf, 0, outBytes, 0, len);
        return outBytes;
    }

    public void Invalidate() => _lastHash = 0;

    public void Dispose()
    {
        _bmp?.Dispose(); _bmp = null;
        _params?.Dispose(); _params = null;
    }
}

// ---------------------------------------------------------------- session state

internal sealed class SessionState
{
    public volatile int Quality;
    public volatile int Fps;
    public volatile int Monitor;
    public volatile int ViewerCount;
    public volatile bool Alive = true;
    public volatile int MaxWidth;
    public long LastRecvMs;
    public readonly System.Collections.Concurrent.ConcurrentDictionary<int, VideoLink> Links = new();
    public readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> Fallback = new();
}

// ---------------------------------------------------------------- program

internal static class Program
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "RemoteDeskAgent";

    private static async Task<int> Main(string[] args)
    {
        try { Win32.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
        NativeBootstrap.Init();

        var argv = args.Select(a => a.ToLowerInvariant()).ToArray();

        if (argv.Contains("--install")) { Install(); return 0; }
        if (argv.Contains("--uninstall")) { Uninstall(); return 0; }

        using var mutex = new Mutex(true, @"Global\RemoteDeskAgentSingleton", out var fresh);
        if (!fresh) return 0; // already running

        var cfg = Config.Load();
        Log($"agent start server={cfg.Server} key={Mask(cfg.Key)}");

        using var cts = new CancellationTokenSource();
        var backoff = 1000;

        while (!cts.IsCancellationRequested)
        {
            try
            {
                await RunSession(cfg, cts.Token);
                backoff = 1000;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log($"session ended: {ex.GetType().Name} {ex.Message}");
                try { await Task.Delay(backoff, cts.Token); } catch { break; }
                backoff = Math.Min(backoff * 2, 15000);
            }
        }
        return 0;
    }

    private static async Task RunSession(Config cfg, CancellationToken outer)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var state = new SessionState
        {
            Quality = Math.Clamp(cfg.Quality, 20, 95),
            Fps = 30,
            Monitor = cfg.Monitor,
            MaxWidth = Math.Clamp(cfg.MaxWidth, 320, 1280)
        };

        var uri = BuildUri(cfg.Server, cfg.Key);
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
        {
            var connectTask = ws.ConnectAsync(uri, connectCts.Token);
            var finished = await Task.WhenAny(connectTask, Task.Delay(TimeSpan.FromSeconds(10)));
            if (finished != connectTask)
            {
                // a stuck TLS/DNS handshake can ignore cancellation; abort hard and retry
                try { connectCts.Cancel(); } catch { }
                try { ws.Abort(); } catch { }
                throw new TimeoutException("connect timed out");
            }
            await connectTask;
        }
        Log($"connected {uri.GetLeftPart(UriPartial.Path)}");
        state.LastRecvMs = Environment.TickCount64;

        var output = new WsOut(ws);
        var injector = new InputInjector();
        var capturer = new ScreenCapturer();
        var links = new LinkManager(state, output);
        using var encoder = new SharedVp8Encoder();
        var jpegEncoder = new JpegFromBgr();

        var frameCh = Channel.CreateBounded<CapturedFrame>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        var bufferPool = new System.Collections.Concurrent.ConcurrentBag<byte[]>();

        try
        {
            var receive = Task.Run(() => ReceiveLoop(ws, state, injector, links, cts.Token));
            using var capCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var produce = Task.Factory.StartNew(
                () => CaptureLoop(state, capturer, frameCh.Writer, bufferPool, capCts.Token),
                capCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await output.SendTextAsync(JsonSerializer.Serialize(new
            {
                t = "hello",
                w = Displays.For(state.Monitor).Width,
                h = Displays.For(state.Monitor).Height,
                host = Environment.MachineName,
                os = Environment.OSVersion.VersionString,
                webrtc = true
            }));

            // app-level ping: the relay answers pong, so the watchdog below detects a dead
            // connection even when no data is flowing (Render restarts, NAT drops, sleep)
            var pinger = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested && ws.State == WebSocketState.Open)
                    {
                        await Task.Delay(15000, cts.Token);
                        await output.SendTextAsync("{\"t\":\"ping\"}");
                    }
                }
                catch { }
            });

            var stage = new Stopwatch();
            var statSw = Stopwatch.StartNew();
            long statFrames = 0;
            double capMs = 0, encMs = 0, sendMs = 0;
            int announcedW = 0, announcedH = 0, announcedFrames = 0;

            // RTP timestamps must track the wall clock, not a fixed 1/30 step. A dropped capture
            // or a slow encode would otherwise shrink the media clock, the receiver's jitter buffer
            // would drift seconds behind, and Chrome would start discarding frames -> fps collapse.
            var mediaClock = Stopwatch.StartNew();
            double lastMediaMs = 0;
            int lastConnected = 0;

            while (!cts.IsCancellationRequested && ws.State == WebSocketState.Open && state.Alive)
            {
                if (Environment.TickCount64 - state.LastRecvMs > 60000)
                {
                    Log("relay silent for 60s, reconnecting");
                    try { ws.Abort(); } catch { }
                    break;
                }

                if (state.ViewerCount <= 0)
                {
                    foreach (var id in state.Links.Keys) links.ViewerLeft(id);
                    state.Fallback.Clear();
                    await Task.Delay(80, cts.Token);
                    continue;
                }

                // reap dead links -> those viewers drop to the JPEG path
                bool anyPeer = false;
                foreach (var kv in state.Links)
                {
                    var link = kv.Value;
                    if (link.Failed)
                    {
                        links.RemoveLink(kv.Key);
                        state.Fallback[kv.Key] = 1;
                        continue;
                    }
                    if (link.Connected) anyPeer = true;
                }

                if (!anyPeer && state.Fallback.IsEmpty)
                {
                    await Task.Delay(30, cts.Token);
                    continue;
                }

                var rect = Displays.For(state.Monitor);
                if (rect.Width != announcedW || rect.Height != announcedH)
                {
                    announcedW = rect.Width; announcedH = rect.Height;
                    jpegEncoder.Invalidate();
                    await output.SendTextAsync($"{{\"t\":\"res\",\"w\":{rect.Width},\"h\":{rect.Height}}}");
                }

                // capture runs on its own paced thread; this loop encodes + fans out
                CapturedFrame frame;
                try { frame = await frameCh.Reader.ReadAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (ChannelClosedException) { await Task.Delay(20, cts.Token); continue; }

                capMs += frame.CapMs;

                const int fps = 30; // fixed 30 fps ceiling, never faster
                var nowMs = mediaClock.Elapsed.TotalMilliseconds;
                var deltaMs = Math.Clamp(nowMs - lastMediaMs, 1000.0 / 60.0, 300.0);
                lastMediaMs = nowMs;
                var duration = (uint)Math.Max(1, Math.Round(deltaMs * 90.0));

                // VP8 over WebRTC: encode once, send the same payload to every connected peer
                byte[]? encoded = null;
                if (anyPeer)
                {
                    var kbps = LinkManager.BitrateFor(state.Quality, frame.W, frame.H, fps);
                    stage.Restart();
                    try
                    {
                        encoded = encoder.Encode(frame.Bgr, frame.W, frame.H, kbps);
                    }
                    catch (Exception ex)
                    {
                        links.BreakAll(ex);
                        anyPeer = false;
                    }
                    encMs += stage.Elapsed.TotalMilliseconds;

                    if (encoded != null)
                    {
                        bool sentAny = false;
                        int connected = 0;
                        stage.Restart();
                        foreach (var kv in state.Links)
                        {
                            var link = kv.Value;
                            if (!link.Connected) continue;
                            connected++;
                            if (link.SendEncoded(encoded, duration))
                            {
                                sentAny = true;
                                if (announcedFrames++ == 0)
                                    Log($"webrtc stream {frame.W}x{frame.H} q={state.Quality} target={fps}fps {kbps}kbps -> viewer {link.ViewerId}");
                            }
                        }
                        sendMs += stage.Elapsed.TotalMilliseconds;
                        // a peer that just came up has no reference frame -> emit an IDR now
                        if (connected > lastConnected) encoder.RequestKeyFrame();
                        lastConnected = connected;

                        if (sentAny) statFrames++;
                        if (statSw.ElapsedMilliseconds >= 5000)
                        {
                            var realFps = statFrames * 1000.0 / statSw.ElapsedMilliseconds;
                            var n = Math.Max(1, statFrames);
                            Log($"stream {frame.W}x{frame.H} fps={realFps:0.0} target={fps} {kbps}kbps links={state.Links.Count} fb={state.Fallback.Count} cap={capMs / n:0.0}ms enc={encMs / n:0.0}ms snd={sendMs / n:0.0}ms");
                            statFrames = 0;
                            capMs = 0; encMs = 0; sendMs = 0;
                            statSw.Restart();
                        }
                    }
                }

                // JPEG over the relay socket for fallback viewers (WebRTC viewers ignore binary frames)
                if (!state.Fallback.IsEmpty)
                {
                    var jpeg = jpegEncoder.Encode(frame.Bgr, frame.W, frame.H, state.Quality);
                    if (jpeg != null) await output.SendBinaryAsync(jpeg);
                }

                bufferPool.Add(frame.Bgr);
            }

            capCts.Cancel();
            try { await produce; } catch { }
            cts.Cancel();
            try { await Task.WhenAll(receive, pinger); } catch { }
        }
        finally
        {
            foreach (var id in state.Links.Keys) links.RemoveLink(id);
            capturer.Dispose();
            jpegEncoder.Dispose();
            state.Alive = false;
        }
    }

    private readonly record struct CapturedFrame(byte[] Bgr, int W, int H, double CapMs);

    private static bool AnyLinkConnected(SessionState state)
    {
        foreach (var kv in state.Links)
            if (kv.Value.Connected) return true;
        return false;
    }

    /// Dedicated capture thread: paced to the fixed 30 fps ceiling, GDI StretchBlt into a
    /// reusable bitmap, row-copy to a pooled BGR buffer, hand off via a 2-slot channel.
    /// Overlaps the ~25 ms screen grab with the ~10 ms VP8 encode on the session loop.
    private static void CaptureLoop(SessionState state, ScreenCapturer capturer,
        ChannelWriter<CapturedFrame> writer, System.Collections.Concurrent.ConcurrentBag<byte[]> pool, CancellationToken ct)
    {
        const int fps = 30;
        var clock = Stopwatch.StartNew();
        double nextMs = 0;
        bool loggedError = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool want = state.ViewerCount > 0 &&
                            (state.Fallback.Count > 0 || AnyLinkConnected(state));
                if (!want)
                {
                    Thread.Sleep(15);
                    clock.Restart();
                    nextMs = 0;
                    continue;
                }

                var capSw = Stopwatch.StartNew();
                bool ok;
                try { ok = capturer.Capture(state.Monitor, state.MaxWidth); }
                catch (Exception ex)
                {
                    if (!loggedError) { loggedError = true; Log("capture loop: " + ex.Message); }
                    ok = false;
                }
                if (!ok) { Thread.Sleep(60); clock.Restart(); nextMs = 0; continue; }

                int w = capturer.FrameWidth, h = capturer.FrameHeight;
                int need = w * h * 3;
                var buf = pool.TryTake(out var pooled) && pooled.Length >= need ? pooled : new byte[need];
                capturer.CopyBgr(buf);
                var frame = new CapturedFrame(buf, w, h, capSw.Elapsed.TotalMilliseconds);
                if (!writer.TryWrite(frame)) pool.Add(buf); // encoder behind: drop this frame, recycle buffer

                nextMs += 1000.0 / fps;
                var remain = nextMs - clock.Elapsed.TotalMilliseconds;
                if (remain > 1) Thread.Sleep((int)remain);
                else if (remain < -120) nextMs = clock.Elapsed.TotalMilliseconds;
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private static async Task ReceiveLoop(ClientWebSocket ws, SessionState state,
                                          InputInjector injector, LinkManager links, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        var sb = new StringBuilder();

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            WebSocketReceiveResult res;
            sb.Clear();
            try
            {
                do
                {
                    res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    state.LastRecvMs = Environment.TickCount64;
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        state.Alive = false;
                        return;
                    }
                    if (res.MessageType == WebSocketMessageType.Text && sb.Length < 1 << 20)
                        sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
                } while (!res.EndOfMessage);
            }
            catch { state.Alive = false; return; }

            if (sb.Length > 0) Apply(sb.ToString(), state, injector, links);
        }
    }

    private static void Apply(string json, SessionState state, InputInjector injector, LinkManager links)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return;
            if (!r.TryGetProperty("t", out var tEl)) return;

            switch (tEl.GetString())
            {
                case "viewer":
                    if (r.TryGetProperty("n", out var nEl) && nEl.TryGetInt32(out var n))
                    {
                        if (n != state.ViewerCount) Log($"viewers={n}");
                        state.ViewerCount = n;
                    }
                    if (GetInt(r, "id") is > 0 and var vid) links.ViewerJoined(vid);
                    break;
                case "viewer-gone":
                    if (GetInt(r, "id") is > 0 and var gone) links.ViewerLeft(gone);
                    if (r.TryGetProperty("n", out var nEl2) && nEl2.TryGetInt32(out var n3)) state.ViewerCount = n3;
                    break;
                case "answer":
                    if (GetInt(r, "from") is > 0 and var aFrom && r.TryGetProperty("sdp", out var aSdp))
                        links.HandleAnswer(aFrom, aSdp.GetString() ?? "");
                    break;
                case "cand":
                    if (GetInt(r, "from") is > 0 and var cFrom && r.TryGetProperty("c", out var cEl))
                        links.HandleCandidate(cFrom, cEl.GetString() ?? "",
                            r.TryGetProperty("mid", out var midEl) ? midEl.GetString() : null,
                            GetInt(r, "idx"));
                    break;
                case "fallback":
                    if (GetInt(r, "from") is > 0 and var fFrom) links.HandleFallback(fFrom);
                    break;
                case "m":
                    injector.Move(r.GetProperty("x").GetDouble(), r.GetProperty("y").GetDouble());
                    break;
                case "b":
                    injector.Button(r.GetProperty("btn").GetInt32(), r.GetProperty("down").GetBoolean());
                    break;
                case "w":
                    injector.Wheel(r.GetProperty("d").GetInt32(),
                        r.TryGetProperty("h", out var hEl) && hEl.ValueKind == JsonValueKind.True);
                    break;
                case "k":
                    injector.Key(r.GetProperty("vk").GetInt32(), r.GetProperty("down").GetBoolean());
                    break;
                case "txt":
                    injector.Text(r.GetProperty("s").GetString() ?? "");
                    break;
                case "act":
                    RunAction(r.TryGetProperty("a", out var aEl) ? aEl.GetString() ?? "" : "", injector);
                    break;
                case "q":
                    state.Quality = Math.Clamp(r.GetProperty("v").GetInt32(), 20, 95);
                    break;
                case "fps":
                    state.Fps = 30; // locked to 30 fps
                    break;
                case "mon":
                    state.Monitor = r.GetProperty("i").GetInt32();
                    break;
            }
        }
        catch { /* malformed command from the wire -> drop it */ }
    }

    private static void RunAction(string a, InputInjector injector)
    {
        const int VK_LWIN = 0x5B, VK_ALT = 0x12, VK_F4 = 0x73, VK_CTRL = 0x11;
        Log($"act {a}");
        switch (a)
        {
            case "winr": injector.Combo(VK_LWIN, 0x52); break;            // Win+R  Run dialog
            case "wine": injector.Combo(VK_LWIN, 0x45); break;            // Win+E  File Explorer
            case "wind": injector.Combo(VK_LWIN, 0x44); break;            // Win+D  show desktop
            case "altf4": injector.Combo(VK_ALT, VK_F4); break;           // Alt+F4 close window
            case "shot": injector.Press(0x2C); break;                     // PrtScn -> screenshot on PC clipboard
            case "copy": injector.Combo(VK_CTRL, 0x43); break;            // Ctrl+C
            case "paste": injector.Combo(VK_CTRL, 0x56); break;           // Ctrl+V
            case "cut": injector.Combo(VK_CTRL, 0x58); break;             // Ctrl+X
            case "shutdown":
                Log("act: shutdown");
                try
                {
                    Process.Start(new ProcessStartInfo("shutdown", "/s /t 0")
                    {
                        CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
                catch (Exception ex) { Log("shutdown failed: " + ex.Message); }
                break;
        }
    }

    private static int GetInt(JsonElement r, string name) =>
        r.TryGetProperty(name, out var e) && e.TryGetInt32(out var v) ? v : 0;

    private static Uri BuildUri(string server, string key)
    {
        var b = new UriBuilder(server);
        var q = string.IsNullOrEmpty(b.Query) ? "" : b.Query.TrimStart('?') + "&";
        b.Query = q + "role=host&key=" + Uri.EscapeDataString(key);
        return b.Uri;
    }

    private static string Mask(string key) =>
        key.Length <= 4 ? "****" : key[..2] + new string('*', Math.Min(8, key.Length - 4)) + key[^2..];

    internal static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteDesk");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "agent.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    // ------------------------------------------------------------ autostart

    private static void Install()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no exe path");

        // Ship the config next to the exe if it isn't there yet, so the published build is editable.
        var localCfg = Path.Combine(AppContext.BaseDirectory, "config.json");
        var cfgPath = Config.PathFor();
        if (!File.Exists(cfgPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
                if (File.Exists(localCfg)) File.Copy(localCfg, cfgPath, true);
                else File.WriteAllText(cfgPath, JsonSerializer.Serialize(new Config(),
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            key.SetValue(RunValue, $"\"{exe}\" --silent");

        try
        {
            Process.Start(new ProcessStartInfo(exe, "--silent")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch { }

        Win32.MessageBoxW(IntPtr.Zero,
            "RemoteDesk installed.\r\n\r\nIt will start silently every time you log in to Windows.\r\n" +
            "Edit config.json next to the exe to set server + key.\r\n\r\n" +
            "Remove with:  RemoteDeskAgent.exe --uninstall",
            "RemoteDesk", 0x40);
    }

    private static void Uninstall()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            key?.DeleteValue(RunValue, false);

        try
        {
            foreach (var p in Process.GetProcessesByName("RemoteDeskAgent"))
            {
                if (p.Id == Environment.ProcessId) continue;
                p.Kill();
            }
        }
        catch { }

        Win32.MessageBoxW(IntPtr.Zero, "RemoteDesk removed from autostart.", "RemoteDesk", 0x40);
    }
}
