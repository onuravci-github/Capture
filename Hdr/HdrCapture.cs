using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Capture;

/// <summary>Output of the GPU conversion.</summary>
public enum HdrOut
{
    /// <summary>8-bit BGRA, sRGB (screenshots).</summary>
    Bgra,
    /// <summary>8-bit NV12, BT.709 limited range (SDR recordings).</summary>
    Nv12,
    /// <summary>10-bit P010, BT.2020 PQ limited range (HDR10 recordings).</summary>
    P010,
}

/// <summary>
/// Converts the HDR desktop (scRGB, linear FP16, 1.0 = 80 nits) on the GPU with a compute shader:
/// SDR output maps Windows' "SDR content brightness" to white and rolls highlights off softly (hue kept, towards white),
/// so the result looks like the screen; HDR10 output encodes BT.2020 PQ. The mouse pointer is blended in linear light.
/// </summary>
sealed class HdrConverter : IDisposable
{
    public const string Shader = @"
Texture2D<float4> Src : register(t0);
Texture2D<float4> Cur : register(t1);
cbuffer P : register(b0)
{
    float White; float PeakNits; int OffX; int OffY;
    int W; int H; int CurX; int CurY;
    int CurW; int CurH; int HasCur; int Pad;
};
#if MODE == 0
RWTexture2D<unorm float4> OutRgba : register(u0);
#elif MODE == 1
RWTexture2D<unorm float> OutY : register(u0);
RWTexture2D<unorm float2> OutUV : register(u1);
#else
RWTexture2D<unorm float> OutY : register(u0);
RWTexture2D<unorm float2> OutUV : register(u1);
#endif

float3 SrgbToLin(float3 v) { return v <= 0.04045 ? v / 12.92 : pow(abs((v + 0.055) / 1.055), 2.4); }
float3 LinToSrgb(float3 v) { return v <= 0.0031308 ? v * 12.92 : 1.055 * pow(abs(v), 1.0 / 2.4) - 0.055; }

// scRGB (linear, 1.0 = 80 nits) of an output pixel, with the pointer blended in
float3 Lin(int2 p)
{
    float3 c = Src.Load(int3(p.x + OffX, p.y + OffY, 0)).rgb;
    if (HasCur != 0)
    {
        int2 q = p - int2(CurX, CurY);
        if (q.x >= 0 && q.y >= 0 && q.x < CurW && q.y < CurH)
        {
            float4 k = Cur.Load(int3(q, 0));
            c = lerp(c, SrgbToLin(k.rgb) * White, k.a);
        }
    }
    return c;
}

// SDR: SDR white -> 1.0 (identical to the screen for SDR content); brighter-than-white highlights keep their hue
// and fade towards white instead of clipping per channel
float3 ToSdr(float3 c)
{
    c = max(c, 0) / White;
    float m = max(c.r, max(c.g, c.b));
    if (m > 1) c = lerp(c / m, float3(1, 1, 1), 1 - 1 / m);
    return LinToSrgb(saturate(c));
}

// HDR10: BT.709 -> BT.2020 primaries, absolute nits (capped at the display peak), SMPTE ST 2084 (PQ)
float3 ToPq(float3 c)
{
    float3x3 M = { 0.627404, 0.329283, 0.043313,
                   0.069097, 0.919540, 0.011362,
                   0.016391, 0.088013, 0.895595 };
    float3 n = min(max(mul(M, c), 0) * 80.0, PeakNits) / 10000.0;
    float3 lp = pow(n, 0.1593017578125);
    return pow((0.8359375 + 18.8515625 * lp) / (1 + 18.6875 * lp), 78.84375);
}

#if MODE == 0
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= W || (int)id.y >= H) return;
    float3 s = ToSdr(Lin(int2(id.xy)));
    OutRgba[id.xy] = float4(s.b, s.g, s.r, 1); // stored as BGRA bytes
}
#else
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    int2 b = int2(id.xy) * 2;
    if (b.x >= W || b.y >= H) return;
    float cb = 0, cr = 0;
    [unroll] for (int i = 0; i < 4; i++)
    {
        int2 p = b + int2(i & 1, i >> 1);
        float3 c = Lin(p);
#if MODE == 1
        float3 e = ToSdr(c);
        float y = dot(e, float3(0.2126, 0.7152, 0.0722));
        OutY[p] = (16.0 + 219.0 * y) / 255.0;
        cb += (e.b - y) / 1.8556; cr += (e.r - y) / 1.5748;
#else
        float3 e = ToPq(c);
        float y = dot(e, float3(0.2627, 0.6780, 0.0593));
        OutY[p] = round(64.0 + 876.0 * y) * 64.0 / 65535.0;
        cb += (e.b - y) / 1.8814; cr += (e.r - y) / 1.4746;
#endif
    }
    cb *= 0.25; cr *= 0.25;
#if MODE == 1
    OutUV[id.xy] = float2((128.0 + 224.0 * cb) / 255.0, (128.0 + 224.0 * cr) / 255.0);
#else
    OutUV[id.xy] = float2(round(512.0 + 896.0 * cb) * 64.0 / 65535.0, round(512.0 + 896.0 * cr) * 64.0 / 65535.0);
#endif
}
#endif
";

    [StructLayout(LayoutKind.Sequential)]
    struct Params
    {
        public float White, PeakNits; public int OffX, OffY;
        public int W, H, CurX, CurY;
        public int CurW, CurH, HasCur, Pad;
    }

    readonly ID3D11Device dev;
    readonly ID3D11DeviceContext ctx;
    readonly ID3D11ComputeShader cs;
    readonly ID3D11Buffer cb;
    readonly ID3D11Texture2D outA, outB;
    // Read-back ring: the CPU maps a frame the GPU finished a couple of frames ago, so it never waits for the GPU
    const int Ring = 3;
    readonly ID3D11Texture2D[] stA = new ID3D11Texture2D[Ring], stB = new ID3D11Texture2D[Ring];
    int next;
    readonly ID3D11UnorderedAccessView uavA, uavB;
    ID3D11Texture2D curTex; ID3D11ShaderResourceView curSrv; int curW, curH;
    public readonly HdrOut Mode;
    public readonly int Width, Height;

    /// <summary>Bytes of one converted frame (BGRA, NV12 or P010, tightly packed).</summary>
    public int FrameBytes => Mode switch { HdrOut.Bgra => Width * Height * 4, HdrOut.Nv12 => Width * Height * 3 / 2, _ => Width * Height * 3 };

    static readonly Dictionary<HdrOut, byte[]> compiled = new();

    public HdrConverter(ID3D11Device dev, ID3D11DeviceContext ctx, HdrOut mode, int width, int height)
    {
        this.dev = dev; this.ctx = ctx; Mode = mode;
        Width = mode == HdrOut.Bgra ? width : width / 2 * 2; Height = mode == HdrOut.Bgra ? height : height / 2 * 2;
        byte[] code;
        lock (compiled)
        {
            if (!compiled.TryGetValue(mode, out code))
            {
                var defines = new[] { new ShaderMacro("MODE", ((int)mode).ToString()) };
                code = Compiler.Compile(Shader, defines, null, "main", "HdrConvert", "cs_5_0", ShaderFlags.OptimizationLevel3).ToArray();
                compiled[mode] = code;
            }
        }
        cs = dev.CreateComputeShader(code);
        cb = dev.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Params>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
        (Format fa, Format fb, int wb, int hb) = mode switch
        {
            HdrOut.Bgra => (Format.R8G8B8A8_UNorm, Format.Unknown, 0, 0),
            HdrOut.Nv12 => (Format.R8_UNorm, Format.R8G8_UNorm, Width / 2, Height / 2),
            _ => (Format.R16_UNorm, Format.R16G16_UNorm, Width / 2, Height / 2),
        };
        outA = Tex(fa, Width, Height, true);
        for (int i = 0; i < Ring; i++) stA[i] = Tex(fa, Width, Height, false);
        uavA = dev.CreateUnorderedAccessView(outA);
        if (fb != Format.Unknown)
        {
            outB = Tex(fb, wb, hb, true);
            for (int i = 0; i < Ring; i++) stB[i] = Tex(fb, wb, hb, false);
            uavB = dev.CreateUnorderedAccessView(outB);
        }
    }

    ID3D11Texture2D Tex(Format f, int w, int h, bool gpu) => dev.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = f, SampleDescription = new SampleDescription(1, 0),
        Usage = gpu ? ResourceUsage.Default : ResourceUsage.Staging,
        BindFlags = gpu ? BindFlags.UnorderedAccess : BindFlags.None,
        CPUAccessFlags = gpu ? CpuAccessFlags.None : CpuAccessFlags.Read,
    });

    /// <summary>Pointer image (straight BGRA, sRGB). Null removes it.</summary>
    public void SetCursor(byte[] bgra, int w, int h)
    {
        curSrv?.Dispose(); curTex?.Dispose(); curSrv = null; curTex = null; curW = curH = 0;
        if (bgra == null || w <= 0 || h <= 0) return;
        var desc = new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
        };
        unsafe
        {
            fixed (byte* p = bgra)
            {
                curTex = dev.CreateTexture2D(desc, new[] { new SubresourceData((IntPtr)p, (uint)(w * 4)) });
            }
        }
        curSrv = dev.CreateShaderResourceView(curTex);
        curW = w; curH = h;
    }

    /// <summary>Converts the (offX, offY) crop of the source and reads it back into dst (FrameBytes long). Waits for the GPU.</summary>
    public void Convert(ID3D11ShaderResourceView src, int offX, int offY, double white, double peakNits, int curX, int curY, bool showCursor, Span<byte> dst)
        => Read(Submit(src, offX, offY, white, peakNits, curX, curY, showCursor), dst);

    /// <summary>Queues the conversion on the GPU; returns the read-back slot to pass to Read later (Ring slots in use).</summary>
    public int Submit(ID3D11ShaderResourceView src, int offX, int offY, double white, double peakNits, int curX, int curY, bool showCursor)
    {
        var p = new Params
        {
            White = (float)Math.Max(0.1, white), PeakNits = (float)Math.Clamp(peakNits, 80, 10000), OffX = offX, OffY = offY,
            W = Width, H = Height, CurX = curX, CurY = curY, CurW = curW, CurH = curH, HasCur = showCursor && curSrv != null ? 1 : 0,
        };
        ctx.UpdateSubresource(in p, cb);
        ctx.CSSetShader(cs);
        ctx.CSSetConstantBuffer(0, cb);
        ctx.CSSetShaderResource(0, src);
        ctx.CSSetShaderResource(1, curSrv);
        ctx.CSSetUnorderedAccessView(0, uavA);
        if (uavB != null) ctx.CSSetUnorderedAccessView(1, uavB);
        uint gx = (uint)((Mode == HdrOut.Bgra ? Width : Width / 2) + 7) / 8, gy = (uint)((Mode == HdrOut.Bgra ? Height : Height / 2) + 7) / 8;
        ctx.Dispatch(gx, gy, 1);
        ctx.CSSetUnorderedAccessView(0, null);
        if (uavB != null) ctx.CSSetUnorderedAccessView(1, null);
        ctx.CSSetShaderResource(0, null);
        ctx.CSSetShaderResource(1, null);

        int slot = next; next = (next + 1) % Ring;
        ctx.CopyResource(stA[slot], outA);
        if (outB != null) ctx.CopyResource(stB[slot], outB);
        ctx.Flush();
        return slot;
    }

    /// <summary>Copies a converted frame into dst (waits only if the GPU has not finished it yet).</summary>
    public void Read(int slot, Span<byte> dst)
    {
        int bpp = Mode switch { HdrOut.Bgra => 4, HdrOut.Nv12 => 1, _ => 2 };
        int n = Copy(stA[slot], Width * bpp, Height, dst);
        if (outB != null) Copy(stB[slot], Width / 2 * 2 * bpp, Height / 2, dst[n..]);
    }

    public const int Slots = Ring;

    int Copy(ID3D11Texture2D st, int rowBytes, int rows, Span<byte> dst)
    {
        var m = ctx.Map(st, 0, MapMode.Read);
        try
        {
            unsafe
            {
                for (int y = 0; y < rows; y++)
                    new ReadOnlySpan<byte>((byte*)m.DataPointer + (long)y * m.RowPitch, rowBytes).CopyTo(dst.Slice(y * rowBytes, rowBytes));
            }
        }
        finally { ctx.Unmap(st, 0); }
        return rowBytes * rows;
    }

    public void Dispose()
    {
        curSrv?.Dispose(); curTex?.Dispose();
        uavA?.Dispose(); uavB?.Dispose(); outA?.Dispose(); outB?.Dispose();
        foreach (var t in stA.Concat(stB)) t?.Dispose();
        cb?.Dispose(); cs?.Dispose();
    }
}

/// <summary>
/// Desktop Duplication of one monitor in FP16 (scRGB) on the GPU that drives it: the same linear HDR image
/// Windows.Graphics.Capture would give, plus the pointer shape and position. Windows hidden from capture stay hidden.
/// </summary>
sealed class DdaSource : IDisposable
{
    public readonly ID3D11Device Device;
    public readonly ID3D11DeviceContext Context;
    readonly IDXGIOutput5 output;
    IDXGIOutputDuplication dup;
    readonly ID3D11Texture2D desk;
    public readonly ID3D11ShaderResourceView DeskSrv;
    public readonly int Width, Height;
    public bool PointerVisible; public int PointerX, PointerY;
    public byte[] PointerBgra; public int PointerW, PointerH; public bool PointerChanged;
    public bool HasFrame;

    DdaSource(IDXGIAdapter1 adapter, IDXGIOutput5 output)
    {
        this.output = output;
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels, out Device, out Context).CheckError();
        var d = output.Description;
        Width = d.DesktopCoordinates.Right - d.DesktopCoordinates.Left;
        Height = d.DesktopCoordinates.Bottom - d.DesktopCoordinates.Top;
        desk = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        DeskSrv = Device.CreateShaderResourceView(desk);
        Duplicate();
    }

    void Duplicate()
    {
        dup?.Dispose();
        dup = output.DuplicateOutput1(Device, new[] { Format.R16G16B16A16_Float });
    }

    /// <summary>Opens the monitor's DXGI output (adapter/output indices from Native.ListMonitors).</summary>
    public static DdaSource Open(Native.MonitorInfo m)
    {
        if (m == null || m.DxgiAdapter < 0) throw new InvalidOperationException("No DXGI output for " + m?.Device);
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        factory.EnumAdapters1((uint)m.DxgiAdapter, out var adapter).CheckError();
        try
        {
            adapter.EnumOutputs((uint)m.DxgiOutput, out var o).CheckError();
            using (o)
            {
                var o5 = o.QueryInterface<IDXGIOutput5>();
                return new DdaSource(adapter, o5);
            }
        }
        finally { adapter.Dispose(); }
    }

    /// <summary>Waits up to timeoutMs for a new desktop image or pointer change and copies it. False on timeout.</summary>
    public bool Acquire(int timeoutMs)
    {
        if (dup == null) { try { Duplicate(); } catch { Thread.Sleep(Math.Max(1, timeoutMs)); return false; } }
        var r = dup.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out var info, out var res);
        if (r.Code == unchecked((int)0x887A0027)) return false;              // DXGI_ERROR_WAIT_TIMEOUT
        if (r.Failure)
        {
            // Access lost (mode change, secure desktop, fullscreen switch): duplicate again next time
            Log.Write($"HDR capture: AcquireNextFrame 0x{r.Code:X8}, duplicating again");
            dup?.Dispose(); dup = null;
            return false;
        }
        try
        {
            // Only frames with LastPresentTime carry a desktop image (others are pointer-only updates)
            if (info.LastPresentTime != 0)
            {
                using var tex = res.QueryInterface<ID3D11Texture2D>();
                Context.CopyResource(desk, tex);
                HasFrame = true;
            }
            if (info.LastMouseUpdateTime != 0)
            {
                PointerVisible = info.PointerPosition.Visible;
                PointerX = info.PointerPosition.Position.X; PointerY = info.PointerPosition.Position.Y;
            }
            if (info.PointerShapeBufferSize > 0) ReadPointerShape(info.PointerShapeBufferSize);
        }
        finally { res?.Dispose(); dup.ReleaseFrame(); }
        return true;
    }

    void ReadPointerShape(uint size)
    {
        var buf = new byte[size];
        unsafe
        {
            fixed (byte* p = buf)
            {
                if (dup.GetFramePointerShape(size, (IntPtr)p, out _, out var si).Failure) return;
                int w = (int)si.Width, h = (int)si.Height, pitch = (int)si.Pitch;
                switch (si.Type)
                {
                    case 1: // monochrome: AND mask then XOR mask, 1 bpp, height counts both
                    {
                        h /= 2;
                        var o = new byte[w * h * 4];
                        for (int y = 0; y < h; y++)
                            for (int x = 0; x < w; x++)
                            {
                                bool and = (buf[y * pitch + x / 8] & (0x80 >> (x % 8))) != 0;
                                bool xor = (buf[(y + h) * pitch + x / 8] & (0x80 >> (x % 8))) != 0;
                                int i = (y * w + x) * 4;
                                if (and && !xor) continue;                       // transparent
                                byte v = (byte)(!and && xor ? 255 : 0);          // white, black (inverted shown as black)
                                o[i] = o[i + 1] = o[i + 2] = v; o[i + 3] = 255;
                            }
                        Set(o, w, h);
                        break;
                    }
                    case 2: // color: straight BGRA
                    {
                        var o = new byte[w * h * 4];
                        for (int y = 0; y < h; y++) Buffer.BlockCopy(buf, y * pitch, o, y * w * 4, w * 4);
                        Set(o, w, h);
                        break;
                    }
                    case 4: // masked color: alpha 0 = opaque color, 0xFF = XOR with the screen
                    {
                        var o = new byte[w * h * 4];
                        for (int y = 0; y < h; y++)
                            for (int x = 0; x < w; x++)
                            {
                                int s = y * pitch + x * 4, i = (y * w + x) * 4;
                                bool xorPx = buf[s + 3] == 0xFF;
                                bool black = buf[s] == 0 && buf[s + 1] == 0 && buf[s + 2] == 0;
                                if (xorPx && black) continue;                    // XOR with 0: transparent
                                o[i] = buf[s]; o[i + 1] = buf[s + 1]; o[i + 2] = buf[s + 2]; o[i + 3] = 255;
                            }
                        Set(o, w, h);
                        break;
                    }
                }
            }
        }

        void Set(byte[] o, int w, int h) { PointerBgra = o; PointerW = w; PointerH = h; PointerChanged = true; }
    }

    public void Dispose()
    {
        try { dup?.Dispose(); } catch { }
        DeskSrv?.Dispose(); desk?.Dispose(); output?.Dispose();
        Context?.ClearState(); Context?.Dispose(); Device?.Dispose();
    }
}

/// <summary>HDR monitors: recording through the GPU conversion, screenshots, and the display's peak brightness.</summary>
static class HdrCapture
{
    /// <summary>Peak luminance the display reports through DXGI (IDXGIOutput6), or 0.</summary>
    public static double MaxLuminance(string gdiDevice)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success; a++)
                using (ad)
                    for (uint o = 0; ad.EnumOutputs(o, out var op).Success; o++)
                        using (op)
                        {
                            using var o6 = op.QueryInterfaceOrNull<IDXGIOutput6>();
                            if (o6 == null) continue;
                            var d = o6.Description1;
                            if (string.Equals(d.DeviceName, gdiDevice, StringComparison.OrdinalIgnoreCase)) return d.MaxLuminance;
                        }
        }
        catch { }
        return 0;
    }

    /// <summary>
    /// Screenshot fix: GDI gives an HDR monitor's desktop clipped at 80 nits (blown out). Replaces every HDR monitor's
    /// part of the frozen virtual screen with its FP16 image converted like the screen shows it.
    /// </summary>
    public static System.Windows.Media.Imaging.BitmapSource FixHdrMonitors(System.Windows.Media.Imaging.BitmapSource frozen)
    {
        var hdrMons = Native.ListMonitors().Where(m => m.DxgiAdapter >= 0 && HdrDisplay.Get(m.Device).Hdr).ToList();
        if (hdrMons.Count == 0) return frozen;
        var virt = Native.VirtualScreen();
        var wb = new System.Windows.Media.Imaging.WriteableBitmap(frozen);
        foreach (var m in hdrMons)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var (px, w, h) = Snapshot(m);
                int x = m.Bounds.Left - virt.Left, y = m.Bounds.Top - virt.Top;
                w = Math.Min(w, wb.PixelWidth - x); h = Math.Min(h, wb.PixelHeight - y);
                wb.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), px, m.Bounds.W * 4, x, y);
                Log.Write($"HDR screenshot {m.Device}: {w}x{h} in {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception ex) { Log.Write($"HDR screenshot {m.Device}: {ex.Message} (GDI image kept)"); }
        }
        wb.Freeze();
        return wb;
    }

    /// <summary>One converted BGRA frame of a monitor (without the pointer).</summary>
    public static (byte[] bgra, int w, int h) Snapshot(Native.MonitorInfo m)
    {
        var info = HdrDisplay.Get(m.Device);
        using var src = DdaSource.Open(m);
        var sw = Stopwatch.StartNew();
        while (!src.HasFrame && sw.ElapsedMilliseconds < 1500) src.Acquire(200);
        if (!src.HasFrame) throw new TimeoutException("no desktop frame");
        using var conv = new HdrConverter(src.Device, src.Context, HdrOut.Bgra, src.Width, src.Height);
        var buf = new byte[conv.FrameBytes];
        conv.Convert(src.DeskSrv, 0, 0, info.SdrWhite, info.MaxNits, 0, 0, false, buf);
        return (buf, conv.Width, conv.Height);
    }
}

/// <summary>
/// Records an HDR monitor (or a region of it): Desktop Duplication in FP16 → GPU conversion (SDR NV12 or HDR10 P010)
/// → raw frames to ffmpeg at a constant frame rate through a named pipe with a large buffer. The GPU copies each new
/// desktop image; conversion runs once per output frame and is read back two frames later (no GPU stall); a separate
/// thread writes to the pipe.
/// </summary>
sealed class HdrRecorder : IDisposable
{
    readonly int offX, offY, fps;
    readonly bool mouse;
    public readonly bool Hdr10;
    readonly HdrDisplay.Info info;
    readonly DdaSource src;
    readonly HdrConverter conv;
    readonly string pipeName = "creaps-capture-" + Guid.NewGuid().ToString("N")[..12];
    readonly System.IO.Pipes.NamedPipeServerStream pipe;
    readonly System.Collections.Concurrent.BlockingCollection<byte[]> queue = new(4);
    readonly System.Collections.Concurrent.ConcurrentBag<byte[]> pool = new();
    Thread capThread, writeThread;
    volatile bool stop;
    public long Frames, Dropped;
    public string Error;
    double convMs, writeMs;

    public int Width => conv.Width;
    public int Height => conv.Height;

    /// <summary>ffmpeg input arguments for the raw frames.</summary>
    // Wall-clock timestamps: if a frame is ever skipped (encoder busy), the video still keeps its real length and stays in
    // sync with the audio; -fps_mode cfr fills the gap.
    public string InputArgs => $"-f rawvideo -pix_fmt {(Hdr10 ? "p010le" : "nv12")} -video_size {Width}x{Height} -framerate {fps} -use_wallclock_as_timestamps 1 -i \\\\.\\pipe\\{pipeName}";

    public HdrRecorder(Native.MonitorInfo m, Native.RECT? crop, int fps, bool mouse, bool hdr10)
    {
        this.fps = fps; this.mouse = mouse; Hdr10 = hdr10;
        info = HdrDisplay.Get(m.Device);
        src = DdaSource.Open(m);
        int w = src.Width, h = src.Height;
        if (crop is { } c)
        {
            offX = Math.Clamp(c.Left - m.Bounds.Left, 0, w - 2); offY = Math.Clamp(c.Top - m.Bounds.Top, 0, h - 2);
            w = Math.Min(c.W, w - offX); h = Math.Min(c.H, h - offY);
        }
        conv = new HdrConverter(src.Device, src.Context, hdr10 ? HdrOut.P010 : HdrOut.Nv12, w, h);
        // The pipe must exist before ffmpeg opens it; ~6 frames of buffer
        pipe = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.Out, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.None, 0, conv.FrameBytes * 6);
        Log.Write($"HDR recorder {m.Device}: {conv.Width}x{conv.Height}+{offX},{offY} @{fps}, {(hdr10 ? "HDR10 P010" : "SDR NV12")}, SDR white {info.SdrWhite:0.00} ({info.SdrWhite * 80:0} nits), peak {info.MaxNits:0} nits");
    }

    /// <summary>The monitor to capture in HDR for this target (screen, region or window on one HDR monitor), or null.</summary>
    public static (Native.MonitorInfo mon, Native.RECT? crop)? Plan(CaptureTarget t)
    {
        Native.MonitorInfo m = null; Native.RECT? crop = null;
        switch (t.Kind)
        {
            case SourceKind.Screen: m = t.Monitor; break;
            case SourceKind.Region:
                m = t.Monitor ?? Native.ListMonitors().FirstOrDefault(x => Contains(x.Bounds, t.Region));
                crop = t.Region; break;
            case SourceKind.Window:
                var wb = Native.WindowBounds(t.Hwnd);
                m = Native.ListMonitors().FirstOrDefault(x => Contains(x.Bounds, wb));
                crop = new Native.RECT { Left = wb.Left, Top = wb.Top, Right = wb.Left + wb.W / 2 * 2, Bottom = wb.Top + wb.H / 2 * 2 };
                break;
            case SourceKind.All:
                var mons = Native.ListMonitors();
                if (mons.Count == 1) m = mons[0];
                break;
        }
        if (m == null || m.DxgiAdapter < 0 || !HdrDisplay.Get(m.Device).Hdr) return null;
        return (m, crop);
    }

    static bool Contains(Native.RECT a, Native.RECT b) => b.Left >= a.Left && b.Top >= a.Top && b.Right <= a.Right && b.Bottom <= a.Bottom;

    public void Start()
    {
        writeThread = new Thread(WriteLoop) { IsBackground = true, Name = "HDR capture writer" };
        capThread = new Thread(CaptureLoop) { IsBackground = true, Name = "HDR capture", Priority = ThreadPriority.AboveNormal };
        writeThread.Start(); capThread.Start();
    }

    byte[] Rent() => pool.TryTake(out var b) ? b : new byte[conv.FrameBytes];

    void CaptureLoop()
    {
        var pending = new Queue<int>();       // submitted read-back slots, oldest first
        bool dirty = true;
        var clock = Stopwatch.StartNew();
        double frameMs = 1000.0 / fps;
        long n = 0;
        try
        {
            while (!stop)
            {
                double due = n * frameMs;
                int wait = (int)Math.Max(0, due - clock.Elapsed.TotalMilliseconds);
                if (src.Acquire(wait)) dirty = true;
                if (clock.Elapsed.TotalMilliseconds < due) continue;
                if (!src.HasFrame) { n++; continue; }
                var tc = Stopwatch.GetTimestamp();
                if (src.PointerChanged) { conv.SetCursor(src.PointerBgra, src.PointerW, src.PointerH); src.PointerChanged = false; }
                // Converting an unchanged desktop again costs the GPU well under a millisecond: simpler than repeating frames
                pending.Enqueue(conv.Submit(src.DeskSrv, offX, offY, info.SdrWhite, info.MaxNits, src.PointerX - offX, src.PointerY - offY, mouse && src.PointerVisible));
                dirty = false;
                if (pending.Count >= HdrConverter.Slots - 1) Emit(pending.Dequeue());
                convMs += Stopwatch.GetElapsedTime(tc).TotalMilliseconds;
                n++;
                // Fell behind: skip frames instead of drifting
                long target = (long)(clock.Elapsed.TotalMilliseconds / frameMs);
                if (target > n + 2) { Dropped += target - n; n = target; }
            }
            while (pending.Count > 0) Emit(pending.Dequeue());
        }
        catch (Exception ex) { Error = ex.Message; Log.Write("HDR capture: " + ex); }
        finally { queue.CompleteAdding(); }
        _ = dirty;
    }

    void Emit(int slot)
    {
        var buf = Rent();
        conv.Read(slot, buf);
        if (!queue.TryAdd(buf, 50)) { Dropped++; pool.Add(buf); return; }   // the writer is behind: drop this frame
        Frames++;
    }

    void WriteLoop()
    {
        try
        {
            pipe.WaitForConnection();
            foreach (var buf in queue.GetConsumingEnumerable())
            {
                var tw = Stopwatch.GetTimestamp();
                pipe.Write(buf, 0, buf.Length);
                writeMs += Stopwatch.GetElapsedTime(tw).TotalMilliseconds;
                pool.Add(buf);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { if (!stop) Error = ex.Message; }
        catch (Exception ex) { Error = ex.Message; Log.Write("HDR capture writer: " + ex); }
        finally { try { pipe.Dispose(); } catch { } }
    }

    /// <summary>Stops capturing, writes what is queued and closes the pipe, so ffmpeg finishes the file.</summary>
    public void Stop()
    {
        if (stop) return;
        stop = true;
        capThread?.Join(3000);
        if (capThread == null) queue.CompleteAdding();
        if (writeThread != null && !writeThread.Join(5000)) { try { pipe.Dispose(); } catch { } }
        if (writeThread == null) { try { pipe.Dispose(); } catch { } }
        Log.Write($"HDR recorder: {Frames} frames, {Dropped} skipped, per frame: convert {convMs / Math.Max(1, Frames):0.0} ms, write {writeMs / Math.Max(1, Frames):0.0} ms{(Error != null ? ", " + Error : "")}");
    }

    public void Dispose() { Stop(); conv.Dispose(); src.Dispose(); queue.Dispose(); }
}
