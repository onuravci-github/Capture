using System.Runtime.InteropServices;

namespace Capture;

/// <summary>
/// Is a monitor in HDR (Windows "Use HDR" / advanced color) mode, and what is its "SDR content brightness"?
/// Read with the DisplayConfig API; nothing is ever changed.
/// </summary>
static class HdrDisplay
{
    /// <param name="Hdr">The monitor shows an HDR (scRGB FP16) desktop.</param>
    /// <param name="SdrWhite">SDR white in scRGB units (1.0 = 80 nits), from the "SDR content brightness" slider.</param>
    /// <param name="MaxNits">Peak brightness the display reports (for HDR10 recordings).</param>
    public sealed record Info(bool Hdr, double SdrWhite, double MaxNits)
    {
        public static readonly Info Sdr = new(false, 1.0, 80);
    }

#if LOCAL_TESTS
    /// <summary>Tests only: pretend monitors are HDR / SDR.</summary>
    internal static Func<string, Info> TestOverride;
#else
    static readonly Func<string, Info> TestOverride = null;
#endif

    static readonly Dictionary<string, Info> cache = new(StringComparer.OrdinalIgnoreCase);
    static DateTime cacheTime;

    /// <summary>HDR state of a monitor by its GDI device name (\\.\DISPLAY1). Re-read at most every 2 seconds.</summary>
    public static Info Get(string gdiDevice)
    {
        if (TestOverride != null) return TestOverride(gdiDevice);
        lock (cache)
        {
            if ((DateTime.Now - cacheTime).TotalSeconds > 2) { cache.Clear(); cacheTime = DateTime.Now; }
            if (cache.TryGetValue(gdiDevice ?? "", out var i)) return i;
            try { i = Query(gdiDevice); } catch (Exception ex) { Log.Write("HDR query: " + ex.Message); i = Info.Sdr; }
            cache[gdiDevice ?? ""] = i;
            return i;
        }
    }

    /// <summary>True if any monitor is in HDR mode (the "Record HDR" setting is shown only then).</summary>
    public static bool AnyHdr() => Native.ListMonitors().Any(m => Get(m.Device).Hdr);

    // ---------- DisplayConfig ----------
    [StructLayout(LayoutKind.Sequential)] struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    struct PathSourceInfo { public LUID AdapterId; public uint Id; public uint ModeInfoIdx; public uint StatusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    struct PathTargetInfo
    {
        public LUID AdapterId; public uint Id; public uint ModeInfoIdx; public uint OutputTechnology; public uint Rotation;
        public uint Scaling; public uint RefreshNum, RefreshDen; public uint ScanLineOrdering; public int TargetAvailable; public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)] struct PathInfo { public PathSourceInfo Source; public PathTargetInfo Target; public uint Flags; }

    [StructLayout(LayoutKind.Sequential, Size = 64)] struct ModeInfo { public uint InfoType; public uint Id; public LUID AdapterId; }

    [StructLayout(LayoutKind.Sequential)] struct Header { public int Type; public int Size; public LUID AdapterId; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceDeviceName { public Header Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName; }

    [StructLayout(LayoutKind.Sequential)]
    struct AdvancedColorInfo { public Header Header; public uint Value; public uint ColorEncoding; public uint BitsPerColorChannel; }

    [StructLayout(LayoutKind.Sequential)] struct SdrWhiteLevel { public Header Header; public uint Level; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PathInfo[] pathArray, ref uint modes, [Out] ModeInfo[] modeArray, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName info);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo info);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SdrWhiteLevel info);

    const uint QDC_ONLY_ACTIVE_PATHS = 2;

    static Info Query(string gdiDevice)
    {
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return Info.Sdr;
        var paths = new PathInfo[np]; var modes = new ModeInfo[nm];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return Info.Sdr;
        for (int i = 0; i < np; i++)
        {
            var p = paths[i];
            var src = new SourceDeviceName { Header = new Header { Type = 1 /*GET_SOURCE_NAME*/, Size = Marshal.SizeOf<SourceDeviceName>(), AdapterId = p.Source.AdapterId, Id = p.Source.Id } };
            if (DisplayConfigGetDeviceInfo(ref src) != 0 || !string.Equals(src.ViewGdiDeviceName, gdiDevice, StringComparison.OrdinalIgnoreCase)) continue;

            var ac = new AdvancedColorInfo { Header = new Header { Type = 9 /*GET_ADVANCED_COLOR_INFO*/, Size = Marshal.SizeOf<AdvancedColorInfo>(), AdapterId = p.Target.AdapterId, Id = p.Target.Id } };
            bool hdr = DisplayConfigGetDeviceInfo(ref ac) == 0 && (ac.Value & 0x2) != 0 /*advancedColorEnabled*/ && (ac.Value & 0x4) == 0 /*not just wide color*/;
            double white = 1.0;
            var wl = new SdrWhiteLevel { Header = new Header { Type = 11 /*GET_SDR_WHITE_LEVEL*/, Size = Marshal.SizeOf<SdrWhiteLevel>(), AdapterId = p.Target.AdapterId, Id = p.Target.Id } };
            if (DisplayConfigGetDeviceInfo(ref wl) == 0 && wl.Level > 0) white = wl.Level / 1000.0; // 1000 = 80 nits
            return new Info(hdr, hdr ? white : 1.0, hdr ? Math.Max(white * 80, HdrCapture.MaxLuminance(gdiDevice)) : 80);
        }
        return Info.Sdr;
    }
}
