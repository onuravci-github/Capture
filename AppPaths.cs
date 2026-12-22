using System.IO;

namespace Capture;

/// <summary>
/// Capture's folders. Settings/log: %APPDATA%\Creaps\Capture, temporary recording parts: %LOCALAPPDATA%\Creaps\Capture
/// (Mac: ~/Library/Application Support/Creaps/Capture and ~/Library/Caches/Creaps.Capture).
/// If CREAPS_DATA_DIR is set, everything goes there and nothing is migrated from the old folder (for tests).
/// On first start, if the new folder does not exist, settings are copied from the old %LOCALAPPDATA%\KesitKayit (the old folder is kept).
/// </summary>
public static class AppPaths
{
    public const string AppId = "Creaps.Capture";

    static readonly object Gate = new();
    static string _data, _cache;

    public static string Override => Environment.GetEnvironmentVariable("CREAPS_DATA_DIR") is { Length: > 0 } d ? d : null;

    /// <summary>Settings and log.</summary>
    public static string Data
    {
        get
        {
            lock (Gate)
            {
                if (_data != null) return _data;
                if (Override is { } o) _data = Path.Combine(o, "Capture");
                else
                {
                    _data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Creaps", "Capture");
#if !MAC
                    if (!Directory.Exists(_data)) MigrateOld(_data);
#endif
                }
                try { Directory.CreateDirectory(_data); } catch { }
                return _data;
            }
        }
    }

    /// <summary>Raw parts during a recording (deleted once the recording is saved/closed).</summary>
    public static string Cache
    {
        get
        {
            lock (Gate)
            {
                _cache ??= Override is { } o ? Path.Combine(o, "Capture-cache")
#if MAC
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", AppId);
#else
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Creaps", "Capture");
#endif
                return _cache;
            }
        }
    }

    /// <summary>Copies the settings of the old recorder (KesitKayit); temporary recording parts (takes) are skipped.</summary>
    static void MigrateOld(string dst) =>
        CopyOldSettings(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KesitKayit"), dst);

    /// <summary>Copies the files of the old folder (not subfolders) into the new one; never overwrites.</summary>
    internal static void CopyOldSettings(string old, string dst)
    {
        try
        {
            if (!Directory.Exists(old)) return;
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(old))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), false);
        }
        catch { }
    }
}
