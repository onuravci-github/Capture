using Creaps.Updates;

namespace Capture;

/// <summary>
/// In-app updates: the automatic daily check, the "Check for updates" button and the update notification.
/// Downloading, verifying and installing is done by the Creaps Installer (CreapsSetup.exe next to the exe).
/// Dev builds (no CreapsSetup.exe) never check.
/// </summary>
static class Updater
{
    static bool configured;
    static InstalledApp installed;

    /// <summary>The installed copy, or null for a dev build.</summary>
    public static InstalledApp Installed
    {
        get
        {
            if (!configured)
            {
                configured = true;
#if LOCAL_TESTS
                // Tests point the check at a local fake GitHub server (plain HTTP is accepted only from localhost).
                var api = Environment.GetEnvironmentVariable("CREAPS_GITHUB_API");
                if (!string.IsNullOrEmpty(api)) { UpdateCheck.ApiBase = api; UpdateCheck.DownloadBase = api; }
#endif
                installed = UpdateCheck.FindInstalled(AppContext.BaseDirectory);
            }
            return installed;
        }
    }

    public static bool CanUpdate => Installed != null;

#if LOCAL_TESTS
    /// <summary>Tests only: show the update section even in a dev build (for screenshots).</summary>
    internal static bool ForceVisible;
    public static bool ShowSection => CanUpdate || ForceVisible;
#else
    public static bool ShowSection => CanUpdate;
#endif

    public static string Version => Installed?.Version ?? typeof(Updater).Assembly.GetName().Version?.ToString(3) ?? "0.0.1";

    static Settings S => App.Me.S;

    /// <summary>A few seconds after start: checks once a day in the background, stays silent unless something new is found.</summary>
    public static async Task AutoCheckAsync()
    {
        if (!CanUpdate) return;
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (!UpdateCheck.ShouldCheckAutomatically(S.LastUpdateCheckUtc, S.CheckForUpdatesAutomatically)) return;
        var info = await Task.Run(() => UpdateCheck.CheckLatest(Installed));
        S.LastUpdateCheckUtc = DateTime.UtcNow; S.Save();
        Log.Write($"Update check (automatic): {info.Status} {info.Version} {info.Message}");
        if (info.Status != UpdateStatus.Available || info.Version == S.SkippedVersion) return;
        // Not while a fullscreen app runs or Do Not Disturb is on, and not during a recording: wait for a calm moment
        while (NotifyPolicy.Quiet() || App.Me.Session != null) await Task.Delay(TimeSpan.FromMinutes(5));
        Show(info);
    }

    /// <summary>The "Check for updates" button: always checks. Returns the text to show next to the button.</summary>
    public static async Task<string> CheckNowAsync()
    {
        if (!CanUpdate) return "";
        var info = await Task.Run(() => UpdateCheck.CheckLatest(Installed));
        S.LastUpdateCheckUtc = DateTime.UtcNow; S.Save();
        Log.Write($"Update check (manual): {info.Status} {info.Version} {info.Message}");
        switch (info.Status)
        {
            case UpdateStatus.Available:
                Show(info);
                return Loc.F("update.ready", "Capture", info.Version);
            case UpdateStatus.UpToDate:
                return Loc.T("update.upToDate");
            default:
                return Loc.T("update.failed");
        }
    }

    public static ShotToast Show(UpdateInfo info) =>
        ShotToast.Update(info.Version, info.Notes(Loc.Lang), () => StartUpdate(info.Version), () => { S.SkippedVersion = info.Version; S.Save(); });

    /// <summary>Hands over to CreapsSetup.exe, which closes Capture gently, updates it and starts it again.</summary>
    public static bool StartUpdate(string version)
    {
        bool ok = UpdateCheck.LaunchUpdate(Installed, version, true);
        Log.Write($"Update to {version}: {(ok ? "installer started" : "could not start the installer")}");
        if (!ok) App.Me.Notify(Loc.T("update.startFailedTitle"), Loc.T("update.startFailed"), true);
        return ok;
    }
}
