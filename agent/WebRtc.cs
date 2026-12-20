// language: C#, file: WebRtc.cs, target: Windows 11 x64, .NET 9
// WebRTC video path: per-viewer RTCPeerConnection (VP8 via libvpx) negotiated over the relay's
// WebSocket signaling. The JPEG-over-WebSocket path stays as fallback for viewers whose ICE/DTLS
// cannot complete (symmetric NAT, blocked UDP, missing vpxmd.dll).

using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace RemoteDesk;

// ---------------------------------------------------------------- native bootstrap

/// The libvpx P/Invoke wrapper (vpxmd.dll) is embedded in the exe. Unpack it under
/// %LOCALAPPDATA%\RemoteDesk\native once and point the Encoders assembly's DllImport
/// resolver at it, so the published agent is a single self-contained file.
internal static class NativeBootstrap
{
    private static bool _done;

    public static void Init()
    {
        if (_done) return;
        _done = true;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RemoteDesk", "native");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "vpxmd.dll");

            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("vpxmd.dll"))
            {
                if (res != null)
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length != res.Length)
                    {
                        using var fs = File.Create(path);
                        res.CopyTo(fs);
                    }
                }
            }
            if (!File.Exists(path)) return;

            var asm = Assembly.GetExecutingAssembly();
            try
            {
                NativeLibrary.SetDllImportResolver(asm, (name, _, _) =>
                    name == "vpxmd" && File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero);
            }
            catch { /* resolver already set */ }
        }
        catch (Exception ex)
        {
            Program.Log("native bootstrap: " + ex.Message);
        }
    }
}

// ---------------------------------------------------------------- WsOut

/// Serialized text/binary send over the session socket (ClientWebSocket is single-writer).
internal sealed class WsOut
{
    private readonly System.Net.WebSockets.ClientWebSocket _ws;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WsOut(System.Net.WebSockets.ClientWebSocket ws) => _ws = ws;

    public Task SendTextAsync(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        return SendAsync(new ArraySegment<byte>(bytes), System.Net.WebSockets.WebSocketMessageType.Text);
    }

    public Task SendBinaryAsync(byte[] data)
    {
        return SendAsync(new ArraySegment<byte>(data), System.Net.WebSockets.WebSocketMessageType.Binary);
    }

    // every send is bounded: a dead socket must abort the session instead of hanging the loop
    private async Task SendAsync(ArraySegment<byte> buf, System.Net.WebSockets.WebSocketMessageType type)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
            throw new TimeoutException("ws send gate timeout");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await _ws.SendAsync(buf, type, true, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            try { _ws.Abort(); } catch { }
            throw;
        }
        finally { _gate.Release(); }
    }
}

// ---------------------------------------------------------------- vp8 encoder

/// One libvpx VP8 encoder shared by every WebRTC viewer: the frame is encoded once and the
/// same VP8 keyframe/delta goes to all connected links (per-link encoding multiplied CPU by
/// the viewer count and starved the capture loop).
///
/// Talks straight to the embedded libvpx build (vpxmd.dll) so the speed knobs the SIPSorcery
/// wrapper hides are available: cpu-used 8, 4 threads, CBR, realtime deadline. The default
/// cpu-used 0 path ran ~17 ms/frame at 720p on this box; this runs in a few ms.
internal sealed unsafe class SharedVp8Encoder : IDisposable
{
    private const int VpxOk = 0;
    private const int ImgFmtI420 = 0x102;
    private const int CtrlCpuUsed = 13;
    private const int FlagForceKf = 1;
    private const uint DeadlineRealtime = 1;
    private const int CpuUsed = 8;
    private const int KeyFrameEvery = 150; // ~5 s at 30 fps

    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vpx_codec_vp8_cx();
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern int vpx_codec_enc_config_default(IntPtr iface, IntPtr cfg, uint usage);
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern int vpx_codec_enc_init_ver(IntPtr ctx, IntPtr iface, IntPtr cfg, int flags, int ver);
    // vpxmd.dll only exports the C API; vpx_codec_control_ is the variadic core the
    // VP8E_SET_CPUUSED macro forwards to (x64 cdecl: ctx, id, int value in registers).
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vpx_codec_control_")]
    private static extern int vpx_control_cpuused(IntPtr ctx, int ctrlId, int value);
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vpx_img_wrap(IntPtr img, int fmt, uint w, uint h, uint align, IntPtr data);
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern int vpx_codec_encode(IntPtr ctx, IntPtr img, long pts, uint duration, int flags, uint deadline);
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr vpx_codec_get_cx_data(IntPtr ctx, ref IntPtr iter);
    [DllImport("vpxmd", CallingConvention = CallingConvention.Cdecl)]
    private static extern int vpx_codec_destroy(IntPtr ctx);

    private IntPtr _ctx, _cfg, _img;
    private int _w, _h, _kbps, _frameIndex;
    private long _pts;
    private bool _disposed;
    private volatile bool _wantKeyFrame;
    private readonly ArrayBufferWriter<byte> _i420 = new(4 << 20);

    /// Next Encode() call emits an IDR. A viewer that just finished ICE/DTLS needs one
    /// immediately — otherwise it waits up to KeyFrameEvery frames staring at nothing.
    public void RequestKeyFrame() => _wantKeyFrame = true;

    public byte[]? Encode(byte[] bgr, int w, int h, int kbps)
    {
        if (_disposed) return null;
        kbps = Math.Clamp(kbps, 150, 12000);
        if (_ctx == IntPtr.Zero || w != _w || h != _h ||
            Math.Abs(kbps - _kbps) > Math.Max(80, _kbps / 8))
        {
            Init(w, h, kbps);
        }

        _i420.Clear();
        PixelConverter.BGRtoI420(_i420, bgr, w, h, w * 3);
        var span = _i420.WrittenSpan;
        if (span.Length < w * h * 3 / 2) return null;

        IntPtr pktIter = IntPtr.Zero;
        byte[]? result = null;
        fixed (byte* data = span)
        {
            vpx_img_wrap(_img, ImgFmtI420, (uint)w, (uint)h, 1, (IntPtr)data);
            bool keyFrame = _frameIndex == 0 || _frameIndex % KeyFrameEvery == 0;
            if (_wantKeyFrame) { _wantKeyFrame = false; keyFrame = true; }
            int flags = keyFrame ? FlagForceKf : 0;
            int rc = vpx_codec_encode(_ctx, _img, _pts++, 1, flags, DeadlineRealtime);
            if (rc != VpxOk) return null;
        }

        IntPtr pkt;
        while ((pkt = vpx_codec_get_cx_data(_ctx, ref pktIter)) != IntPtr.Zero)
        {
            if (Marshal.ReadInt32(pkt, 0) == 0) // VPX_CODEC_CX_FRAME_PKT
            {
                var buf = Marshal.ReadIntPtr(pkt, 8);
                var sz = (int)Marshal.ReadInt64(pkt, 16);
                if (sz > 0)
                {
                    result = new byte[sz];
                    Marshal.Copy(buf, result, 0, sz);
                }
            }
        }
        _frameIndex++;
        return result;
    }

    private void Init(int w, int h, int kbps)
    {
        if (_ctx != IntPtr.Zero) vpx_codec_destroy(_ctx);
        else
        {
            _ctx = Marshal.AllocHGlobal(2048); // vpx_codec_ctx_t
            _cfg = Marshal.AllocHGlobal(384);  // vpx_codec_enc_cfg_t
            _img = Marshal.AllocHGlobal(256);  // vpx_image_t
        }
        NativeMemory.Clear((void*)_ctx, 2048);
        NativeMemory.Clear((void*)_cfg, 384);
        NativeMemory.Clear((void*)_img, 256);

        var iface = vpx_codec_vp8_cx();
        int rc = vpx_codec_enc_config_default(iface, _cfg, 0);
        if (rc != VpxOk) throw new InvalidOperationException("vpx_codec_enc_config_default failed: " + rc);

        // offsets from SIPSorceryMedia.Encoders' VpxCodecEncCfg explicit layout (384 bytes)
        int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        Marshal.WriteInt32(_cfg, 4, threads);   // g_threads
        Marshal.WriteInt32(_cfg, 12, w);        // g_w
        Marshal.WriteInt32(_cfg, 16, h);        // g_h
        Marshal.WriteInt32(_cfg, 72, 1);        // rc_end_usage = VPX_CBR
        Marshal.WriteInt32(_cfg, 112, kbps);    // rc_target_bitrate

        rc = vpx_codec_enc_init_ver(_ctx, iface, _cfg, 0, 23);
        if (rc != VpxOk) throw new InvalidOperationException("vpx_codec_enc_init_ver failed: " + rc);
        rc = vpx_control_cpuused(_ctx, CtrlCpuUsed, CpuUsed);
        if (rc != VpxOk) throw new InvalidOperationException("VP8E_SET_CPUUSED failed: " + rc);

        _w = w; _h = h; _kbps = kbps; _frameIndex = 0; _pts = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_ctx != IntPtr.Zero) vpx_codec_destroy(_ctx); } catch { }
        if (_ctx != IntPtr.Zero) Marshal.FreeHGlobal(_ctx);
        if (_cfg != IntPtr.Zero) Marshal.FreeHGlobal(_cfg);
        if (_img != IntPtr.Zero) Marshal.FreeHGlobal(_img);
        _ctx = _cfg = _img = IntPtr.Zero;
    }
}

// ---------------------------------------------------------------- video link

/// One viewer's peer connection: sendonly VP8 track + RTP out over an ICE/DTLS transport.
internal sealed class VideoLink : IDisposable
{
    public int ViewerId { get; }
    public RTCPeerConnection Pc { get; }

    public volatile bool Connected;   // ICE/DTLS up, safe to send media
    public volatile bool Failed;      // negotiation or transport failed -> drop to JPEG
    public bool RemoteReady { get; private set; }
    public long FramesSent;

    private volatile bool _disposed;
    private readonly ConcurrentQueue<RTCIceCandidateInit> _pending = new();

    public VideoLink(int viewerId)
    {
        ViewerId = viewerId;

        var cfg = new RTCConfiguration
        {
            X_GatherTimeoutMs = 1800, // keep the handshake snappy when STUN is blocked
            iceServers = new List<RTCIceServer>
            {
                new() { urls = "stun:stun.l.google.com:19302" }
            }
        };

        Pc = new RTCPeerConnection(cfg);
        Pc.onconnectionstatechange += st =>
        {
            Program.Log($"link {ViewerId}: conn={st}");
            if (st == RTCPeerConnectionState.connected) Connected = true;
            else if (st is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed
                          or RTCPeerConnectionState.disconnected)
            {
                Connected = false;
                if (st == RTCPeerConnectionState.failed) Failed = true;
            }
        };
        Pc.oniceconnectionstatechange += st =>
        {
            if (st == RTCIceConnectionState.connected) Connected = true;
            if (st == RTCIceConnectionState.failed) Failed = true;
            if (st == RTCIceConnectionState.disconnected) Connected = false;
            Program.Log($"link {ViewerId}: ice={st}");
        };
    }

    /// add the sendonly VP8 track, produce an offer with ICE candidates already gathered
    public RTCSessionDescriptionInit CreateOffer()
    {
        var track = new MediaStreamTrack(
            new VideoFormat(VideoCodecsEnum.VP8, 96, 90000), MediaStreamStatusEnum.SendOnly);
        Pc.addTrack(track);

        var offer = Pc.createOffer(new RTCOfferOptions { X_WaitForIceGatheringToComplete = true });
        if (string.IsNullOrEmpty(offer?.sdp)) throw new InvalidOperationException("createOffer returned empty sdp");
        var res = Pc.setLocalDescription(offer).GetAwaiter().GetResult();
        if (res != SetDescriptionResultEnum.OK) throw new InvalidOperationException("setLocalDescription: " + res);
        return offer;
    }

    public void SetAnswer(string sdp)
    {
        var res = Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = sdp });
        if (res != SetDescriptionResultEnum.OK)
        {
            Program.Log($"link {ViewerId}: answer rejected: {res}");
            Failed = true;
            return;
        }
        RemoteReady = true;
        while (_pending.TryDequeue(out var c))
            try { Pc.addIceCandidate(c); } catch { }
    }

    public void AddRemoteCandidate(string candidate, string? sdpMid, int idx)
    {
        var init = new RTCIceCandidateInit
        {
            candidate = candidate,
            sdpMid = sdpMid,
            sdpMLineIndex = (ushort)Math.Clamp(idx, 0, 65535)
        };
        if (RemoteReady) { try { Pc.addIceCandidate(init); } catch { } }
        else _pending.Enqueue(init);
    }

    /// Send one already-encoded VP8 frame as RTP.
    public bool SendEncoded(byte[] encoded, uint durationRtpUnits)
    {
        if (_disposed || !Connected) return false;

        try
        {
            Pc.SendVideo(durationRtpUnits, encoded);
            FramesSent++;
            return true;
        }
        catch (Exception ex)
        {
            Program.Log($"link {ViewerId}: SendVideo failed {ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Connected = false;
        try { Pc.Close("viewer gone"); } catch { }
    }
}

// ---------------------------------------------------------------- link manager

/// Owns the viewer id -> VideoLink map. Signaling comes from the viewer's WebRTC answer/candidates;
/// everything else is driven from the capture loop reading State.Links.
internal sealed class LinkManager
{
    private readonly SessionState _state;
    private readonly WsOut _out;

    public volatile bool WebRtcBroken;

    public LinkManager(SessionState state, WsOut output)
    {
        _state = state;
        _out = output;
    }

    private async Task SendSignalAsync(int viewerId, string json)
    {
        try { await _out.SendTextAsync(json).ConfigureAwait(false); }
        catch (Exception ex) { Program.Log($"signal {viewerId} send failed: {ex.Message}"); }
    }

    public void ViewerJoined(int viewerId)
    {
        RemoveLink(viewerId);

        if (WebRtcBroken)
        {
            _state.Fallback[viewerId] = 1;
            _ = SendSignalAsync(viewerId, JsonSerializer.Serialize(new { t = "webrtc-unavailable", to = viewerId }));
            return;
        }

        VideoLink link;
        try { link = new VideoLink(viewerId); }
        catch (Exception ex)
        {
            Program.Log($"link {viewerId}: init failed {ex.GetType().Name} {ex.Message}");
            MarkBroken(viewerId, ex);
            return;
        }
        _state.Links[viewerId] = link;

        _ = Task.Run(async () =>
        {
            try
            {
                var offer = link.CreateOffer();
                Program.Log($"link {viewerId}: offer ready ({offer.sdp!.Length} chars)");
                await SendSignalAsync(viewerId, JsonSerializer.Serialize(new { t = "sdp", to = viewerId, sdp = offer.sdp }));
            }
            catch (Exception ex)
            {
                Program.Log($"link {viewerId}: offer failed {ex.GetType().Name} {ex.Message}");
                RemoveLink(viewerId);
                MarkBroken(viewerId, ex);
            }
        });
    }

    /// crypto/libvpx missing -> every viewer gets the JPEG path from now on
    private void MarkBroken(int viewerId, Exception ex)
    {
        var msg = ex.ToString();
        if (msg.Contains("vpx", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("DllNotFound", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("BadImageFormat", StringComparison.OrdinalIgnoreCase) ||
            ex is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            WebRtcBroken = true;
            Program.Log("WebRTC disabled for this run (native/codec init failure), using JPEG fallback");
        }
        _state.Fallback[viewerId] = 1;
        _ = SendSignalAsync(viewerId, JsonSerializer.Serialize(new { t = "webrtc-unavailable", to = viewerId }));
    }

    /// crypto/libvpx failed mid-run -> tear down every link and put all viewers on JPEG
    public void BreakAll(Exception ex)
    {
        WebRtcBroken = true;
        Program.Log("WebRTC disabled for this run (encoder/codec failure): " + ex.Message);
        foreach (var id in _state.Links.Keys.ToArray())
        {
            RemoveLink(id);
            _state.Fallback[id] = 1;
            _ = SendSignalAsync(id, JsonSerializer.Serialize(new { t = "webrtc-unavailable", to = id }));
        }
    }

    public void ViewerLeft(int viewerId)
    {
        RemoveLink(viewerId);
        _state.Fallback.TryRemove(viewerId, out _);
    }

    public void HandleAnswer(int viewerId, string sdp)
    {
        if (_state.Links.TryGetValue(viewerId, out var link)) link.SetAnswer(sdp);
    }

    public void HandleCandidate(int viewerId, string candidate, string? sdpMid, int idx)
    {
        if (_state.Links.TryGetValue(viewerId, out var link)) link.AddRemoteCandidate(candidate, sdpMid, idx);
    }

    public void HandleFallback(int viewerId)
    {
        RemoveLink(viewerId);
        _state.Fallback[viewerId] = 1;
        Program.Log($"viewer {viewerId}: fallback to JPEG");
    }

    public void RemoveLink(int viewerId)
    {
        if (_state.Links.TryRemove(viewerId, out var link)) link.Dispose();
    }

    public static int BitrateForQuality(int quality)
    {
        // quality slider 25..90 -> ~350..3600 kbps, softly scaled later by resolution/fps
        return (int)Math.Clamp(350 + (quality - 25) * 50, 300, 4000);
    }

    public static int BitrateFor(int quality, int w, int h, int fps)
    {
        var baseKbps = BitrateForQuality(quality);
        var scale = Math.Clamp((w * (double)h) / (1280.0 * 720.0), 0.35, 2.2);
        var fpsScale = Math.Clamp(fps / 15.0, 0.4, 1.4);
        return (int)Math.Clamp(baseKbps * scale * Math.Sqrt(fpsScale), 250, 9000);
    }
}
