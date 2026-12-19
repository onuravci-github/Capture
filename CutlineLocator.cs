using System.IO;
using Microsoft.Win32;

namespace Capture;

/// <summary>
/// Finds Cutline.exe for "Open in Cutline": the default install folder, the Creaps folder next to Capture,
/// the App Paths entry and the Creaps Installer uninstall entry ("Apps & features"). Null if not found.
/// </summary>
static class CutlineLocator
{
    public static string Find()
    {
        foreach (var c in Candidates())
        {
            try { if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return Path.GetFullPath(c); } catch { }
        }
        return null;
    }

    static IEnumerable<string> Candidates()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Programs", "Creaps", "Cutline", "Cutline.exe");
        // If Capture is installed elsewhere, Cutline is usually next to it: ...\Creaps\Capture → ...\Creaps\Cutline
        yield return Path.Combine(AppContext.BaseDirectory, "..", "Cutline", "Cutline.exe");
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            yield return Read(root, @"Software\Microsoft\Windows\CurrentVersion\App Paths\Cutline.exe", "");
            // Creaps Installer entry; the "_is1" one was written by the older Inno Setup installers
            foreach (var id in new[] { "Creaps.Cutline", "Creaps.Cutline_is1" })
            {
                var dir = Read(root, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + id, "InstallLocation");
                if (!string.IsNullOrEmpty(dir)) yield return Path.Combine(dir, "Cutline.exe");
            }
        }
    }

    static string Read(RegistryKey root, string key, string name)
    {
        try { using var k = root.OpenSubKey(key); return (k?.GetValue(name) as string)?.Trim('"'); }
        catch { return null; }
    }
}
