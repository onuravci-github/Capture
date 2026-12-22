using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Creaps.Updates;

namespace Capture;

/// <summary>
/// Updates from the same GitHub releases as the Windows app. A release that has no Mac file yet is simply not offered.
/// The new version is checked with SHA-256, swapped in after Capture has closed, and opened again.
/// </summary>
public static class MacUpdate
{
    const string Repo = "onuravci-github/Capture";
    const string Page = "https://github.com/" + Repo + "/releases/latest";
    public static string Version => typeof(MacUpdate).Assembly.GetName().Version.ToString(3);
    static string Arch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    static string Bundle => LoginItem.Bundle;
    public static bool CanUpdate => Bundle != null;
    /// <summary>What the script that swaps the versions had to say.</summary>
    static string SwapLog => Path.Combine(AppPaths.Data, "update.log");
    static bool busy;
    static Settings S => App.Me.S;

    sealed record Release(string Version, string Notes, string Zip, string Sha, string Name);

    static async Task<Release> Newer()
    {
        using var http = Client(30);
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        S.LastUpdateCheckUtc = DateTime.UtcNow; S.Save();
        var o = doc.RootElement;
        var v = o.GetProperty("tag_name").GetString().TrimStart('v');
        var name = $"Capture-{v}-Mac-{Arch}.zip";
        string Url(string n) => o.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == n).Select(a => a.GetProperty("browser_download_url").GetString()).FirstOrDefault();
        string zip = Url(name), sha = Url(name + ".sha256");
        bool newer = zip != null && sha != null && UpdateCheck.BelongsToRepo(zip, Repo) && UpdateCheck.BelongsToRepo(sha, Repo) && UpdateCheck.CompareVersions(v, Version) > 0;
        return newer ? new Release(v, Notes(o.GetProperty("body").GetString(), Loc.Lang == "tr"), zip, sha, name) : null;
    }

    static HttpClient Client(int seconds) { var h = new HttpClient { Timeout = TimeSpan.FromSeconds(seconds) }; h.DefaultRequestHeaders.UserAgent.ParseAdd("Creaps-Capture/" + Version); return h; }

    internal static string Notes(string body, bool turkish)
    {
        body = (body ?? "").Replace("\r\n", "\n"); int i = body.IndexOf("## Türkçe", StringComparison.Ordinal);
        return i < 0 ? body.Trim() : turkish ? body[(i + 9)..].Trim() : body[..i].Trim();
    }

    /// <summary>Once a day in the background; silent unless something new is found, and never during a recording.</summary>
    public static async Task AutoCheck()
    {
        if (busy || !CanUpdate || !UpdateCheck.ShouldCheckAutomatically(S.LastUpdateCheckUtc, S.CheckForUpdatesAutomatically)) return;
        busy = true;
        try
        {
            var r = await Newer();
            if (r == null || r.Version == S.SkippedVersion) return;
            while (!App.Me.Idle) await Task.Delay(TimeSpan.FromMinutes(5));
            Offer(r);
        }
        catch (Exception e) { Log.Write("Update check: " + e.Message); }
        finally { busy = false; }
    }

    /// <summary>The "Check for updates" button. Returns the text to show next to it.</summary>
    public static async Task<string> CheckNow()
    {
        if (busy || !CanUpdate) return "";
        busy = true;
        try { var r = await Newer(); if (r == null) return Loc.T("update.upToDate"); Offer(r); return Loc.F("update.ready", "Capture", r.Version); }
        catch (Exception e) { Log.Write("Update check: " + e.Message); return Loc.T("update.failed"); }
        finally { busy = false; }
    }

    static void Offer(Release r)
    {
        // a standard user can't replace an app an administrator installed: lead to the download page instead
        bool can = MacSystem.CanWrite(Bundle) && MacSystem.CanWrite(Path.GetDirectoryName(Bundle));
        ShotToast.Update(r.Version, can ? r.Notes : Loc.T("mac.update.noRights"), () => { if (can) _ = Install(r); else Files.OpenUrl(Page); }, () => { S.SkippedVersion = r.Version; S.Save(); });
    }

    // ---------- installing ----------

    // $1 Capture's process, $2 the installed app, $3 the new app, $4 the download folder, $5 the log. Paths are arguments, never part of this text.
    // The copy is made next to the old version first, so the change itself is two renames; if anything fails, the old version stays or comes back.
    const string Swap = """
        (: >"$5") 2>/dev/null && exec >"$5" 2>&1
        n=0
        while kill -0 "$1" 2>/dev/null; do
          n=$((n+1)); if [ $n -gt 300 ]; then echo "Capture did not close"; rm -rf "$4"; exit 1; fi
          sleep 0.2
        done
        rm -rf "$2.new" "$2.old"
        if [ -e "$2.new" ] || [ -e "$2.old" ]; then echo "files of an earlier update are in the way"
        elif /usr/bin/ditto "$3" "$2.new" && mv "$2" "$2.old"; then
          if mv "$2.new" "$2"; then rm -rf "$2.old"; else mv "$2.old" "$2"; fi
        fi
        rm -rf "$2.new" "$4"
        /usr/bin/open "$2" || { sleep 2; /usr/bin/open "$2"; }
        """;

    static async Task Install(Release r)
    {
        if (busy) return;
        busy = true;
        string dir = null;
        try
        {
            if (!App.Me.Idle) { App.Me.Notify(Loc.F("update.ready", "Capture", r.Version), Loc.T("mac.update.busy"), true); return; }
            App.Me.Notify(Loc.F("mac.update.loading", r.Version), Loc.T("mac.update.text"));
            dir = Directory.CreateTempSubdirectory("capture-update-").FullName;
            var fresh = await Task.Run(() => Download(r, dir));
            if (!App.Me.Idle) { App.Me.Notify(Loc.F("update.ready", "Capture", r.Version), Loc.T("mac.update.busy"), true); return; }
            S.Updating = r.Version; S.Save();
            MacSystem.SpawnDetached("/bin/sh", "-c", Swap.Replace("\r", ""), "capture-update", Environment.ProcessId.ToString(), Bundle, fresh, dir, SwapLog);
            dir = null;   // the script needs it and deletes it
            App.Me.Quit();
        }
        catch (Exception e)
        {
            S.Updating = ""; S.Save();
            Log.Write("Update: " + e); App.Me.Notify(Loc.T("update.startFailedTitle"), Loc.T("mac.update.failed"), true);
        }
        finally { busy = false; if (dir != null) try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Downloads, checks and unpacks the new version. Returns the path of the new Capture.app.</summary>
    static async Task<string> Download(Release r, string dir)
    {
        using var http = Client(30);
        var zip = Path.Combine(dir, r.Name);
        // HttpClient's own limit ends when the headers arrive. This one starts again with every piece: slow is fine, silent is not
        var quiet = TimeSpan.FromSeconds(60);
        using var stalled = new CancellationTokenSource(quiet);
        await using (var from = await http.GetStreamAsync(r.Zip, stalled.Token))
        await using (var to = File.Create(zip))
        {
            var buffer = new byte[1 << 16]; int n;
            while ((n = await from.ReadAsync(buffer, stalled.Token)) > 0) { await to.WriteAsync(buffer.AsMemory(0, n)); stalled.CancelAfter(quiet); }
        }
        var want = UpdateCheck.ExpectedHash(await http.GetStringAsync(r.Sha), r.Name);
        if (want == null || want != UpdateCheck.HexSha256(zip)) throw new InvalidDataException("SHA-256 mismatch");
        var (exit, output) = await Files.Tool("/usr/bin/ditto", 300_000, "-x", "-k", zip, dir);
        var fresh = Path.Combine(dir, "Capture.app");
        if (exit != 0 || !File.Exists(Path.Combine(fresh, "Contents/MacOS/Capture"))) throw new InvalidDataException("Bad update package: " + output);
        return fresh;
    }

    /// <summary>At every start: did the last update arrive? A failed one is reported once and not offered by itself again.</summary>
    public static void AtStart()
    {
        if (string.IsNullOrEmpty(S.Updating)) return;
        var wanted = S.Updating; S.Updating = "";
        if (UpdateCheck.CompareVersions(Version, wanted) < 0)
        {
            S.SkippedVersion = wanted;
            string why = ""; try { why = File.ReadAllText(SwapLog).Trim(); } catch { }
            Log.Write($"Update to {wanted} did not arrive: {why}");
            Avalonia.Threading.DispatcherTimer.RunOnce(() => App.Me.Notify(Loc.T("update.startFailedTitle"), Loc.T("mac.update.failed"), true), TimeSpan.FromSeconds(3));
        }
        S.Save();
    }
}
