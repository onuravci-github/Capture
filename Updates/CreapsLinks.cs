// Creaps shared links: Creaps Hub (find / open / install), feedback mail draft, "Buy me a coffee".
// Reference copy lives in CreapsInstaller\shared\. Every app copies this file unchanged (like UpdateCheck.cs).
// C# 5 compatible (Bridge builds with the .NET Framework csc): no string interpolation, no ?. , no expression bodies.
// Only BCL types. Needs UpdateCheck.cs (namespace Creaps.Updates) next to it for the download + SHA-256 check.
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Creaps.Updates
{
    public static class CreapsLinks
    {
        // ------------------------------------------------------------------ Creaps Hub

        /// <summary>The Hub's GitHub repository (its release has CreapsHub.exe + CreapsHub.exe.sha256).</summary>
        public const string HubRepo = "onuravci-github/CreapsInstaller";

        /// <summary>HKCU key the Hub writes when it installs itself; value "Path" = full path of CreapsHub.exe.</summary>
        public const string HubKey = @"Software\Creaps\Hub";

        /// <summary>Where the Hub lives once installed: %LOCALAPPDATA%\Programs\Creaps Hub\CreapsHub.exe (no admin needed).</summary>
        public static string HubInstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Creaps Hub"); }
        }

        /// <summary>Full path of the installed Hub, or null if it is not installed.</summary>
        public static string FindHub()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(HubKey))
                {
                    var p = k == null ? null : k.GetValue("Path") as string;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                }
            }
            catch { }
            var d = Path.Combine(HubInstallDir, "CreapsHub.exe");
            return File.Exists(d) ? d : null;
        }

        public static bool HubInstalled { get { return FindHub() != null; } }

        /// <summary>Starts the installed Hub. False if it is not installed or could not start.</summary>
        public static bool OpenHub()
        {
            var p = FindHub();
            if (p == null) return false;
            try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(p) }); return true; }
            catch { return false; }
        }

        /// <summary>
        /// Downloads the latest CreapsHub.exe from the Hub's GitHub release, checks its SHA-256 and starts it from its install
        /// folder; the Hub then finishes installing itself (shortcuts, registry). Blocking: call it on a background thread.
        /// progress: (bytes, total) as it downloads. Returns null on success, else a short English reason for the log
        /// (show the user a calm, translated message instead).
        /// </summary>
        public static string InstallHub(string userAgent, Action<long, long> progress, Func<bool> cancel)
        {
            string dir = HubInstallDir, exe = Path.Combine(dir, "CreapsHub.exe");
            string tmp = Path.Combine(Path.GetTempPath(), "Creaps-HubGet-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(tmp);
                string b = UpdateCheck.DownloadBase.TrimEnd('/') + "/" + HubRepo + "/releases/latest/download/";
                string shaFile = Path.Combine(tmp, "CreapsHub.exe.sha256"), file = Path.Combine(tmp, "CreapsHub.exe");
                UpdateCheck.Download(b + "CreapsHub.exe.sha256", shaFile, userAgent, null, cancel);
                UpdateCheck.Download(b + "CreapsHub.exe", file, userAgent, progress, cancel);
                if (cancel != null && cancel()) return "cancelled";
                var expected = UpdateCheck.ExpectedHash(File.ReadAllText(shaFile), "CreapsHub.exe");
                if (expected == null || !string.Equals(expected, UpdateCheck.HexSha256(file), StringComparison.OrdinalIgnoreCase)) return "SHA-256 mismatch";
                Directory.CreateDirectory(dir);
                if (File.Exists(exe)) { try { File.Delete(exe); } catch { File.Move(exe, exe + "." + DateTime.Now.Ticks + ".old"); } }
                File.Move(file, exe);
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = dir });
                return null;
            }
            catch (Exception e) { return e.Message; }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }

        // ------------------------------------------------------------------ Feedback mail

        public const string FeedbackAddress = "creapsgame@gmail.com";

        /// <summary>"Windows 11 24H2 (build 26100)" style text, for the feedback draft.</summary>
        public static string WindowsText()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int build = 0;
                    int.TryParse(k == null ? "" : (k.GetValue("CurrentBuildNumber") as string ?? ""), out build);
                    string disp = k == null ? null : (k.GetValue("DisplayVersion") as string ?? k.GetValue("ReleaseId") as string);
                    return (build >= 22000 ? "Windows 11" : "Windows 10") + (string.IsNullOrEmpty(disp) ? "" : " " + disp) + " (build " + build + ")";
                }
            }
            catch { return Environment.OSVersion.VersionString; }
        }

        /// <summary>Subject of the feedback mail: "Toolbelt 0.0.4 · Feedback" / "Toolbelt 0.0.4 · Geri bildirim".</summary>
        public static string FeedbackSubject(string app, string version, bool turkish)
        {
            return app + " " + version + " · " + (turkish ? "Geri bildirim" : "Feedback");
        }

        /// <summary>
        /// The ready-made draft: a short greeting, sections to fill in, and the app / version / Windows / language details
        /// at the bottom. Nothing personal is added.
        /// </summary>
        public static string FeedbackBody(string app, string version, bool turkish)
        {
            var sb = new StringBuilder();
            string line = "──────────────────────";
            if (turkish)
            {
                sb.Append("Merhaba Creaps,\r\n\r\n");
                sb.Append(app).Append(" hakkında yazıyorum.\r\n\r\n");
                sb.Append("Konu:  [ Öneri  /  Hata  /  Soru  /  Diğer ]\r\n\r\n");
                sb.Append("Ne oldu ya da ne istiyorum:\r\n\r\n\r\n\r\n");
                sb.Append("(Hataysa) nasıl tekrar oluyor:\r\n1. \r\n2. \r\n3. \r\n\r\n");
                sb.Append("Ekran görüntüsü varsa bu maile ekleyebilirsin.\r\n\r\n");
                sb.Append(line).Append("\r\n");
                sb.Append("Uygulama:  ").Append(app).Append(" ").Append(version).Append("\r\n");
                sb.Append("Windows:   ").Append(WindowsText()).Append("\r\n");
                sb.Append("Dil:       Türkçe\r\n");
                sb.Append(line).Append("\r\n\r\n");
                sb.Append("Teşekkürler!\r\n");
            }
            else
            {
                sb.Append("Hi Creaps,\r\n\r\n");
                sb.Append("I'm writing about ").Append(app).Append(".\r\n\r\n");
                sb.Append("Type:  [ Idea  /  Bug  /  Question  /  Other ]\r\n\r\n");
                sb.Append("What happened, or what I'd like:\r\n\r\n\r\n\r\n");
                sb.Append("(If it's a bug) how to make it happen again:\r\n1. \r\n2. \r\n3. \r\n\r\n");
                sb.Append("Feel free to attach a screenshot.\r\n\r\n");
                sb.Append(line).Append("\r\n");
                sb.Append("App:       ").Append(app).Append(" ").Append(version).Append("\r\n");
                sb.Append("Windows:   ").Append(WindowsText()).Append("\r\n");
                sb.Append("Language:  English\r\n");
                sb.Append(line).Append("\r\n\r\n");
                sb.Append("Thanks!\r\n");
            }
            return sb.ToString();
        }

        /// <summary>mailto: link with the draft (opens the default mail app).</summary>
        public static string FeedbackMailto(string app, string version, bool turkish)
        {
            return "mailto:" + FeedbackAddress + "?subject=" + Uri.EscapeDataString(FeedbackSubject(app, version, turkish))
                + "&body=" + Uri.EscapeDataString(FeedbackBody(app, version, turkish));
        }

        /// <summary>The same draft in Gmail's web compose window (for PCs with no mail app set up).</summary>
        public static string FeedbackGmailUrl(string app, string version, bool turkish)
        {
            return "https://mail.google.com/mail/?view=cm&fs=1&to=" + Uri.EscapeDataString(FeedbackAddress)
                + "&su=" + Uri.EscapeDataString(FeedbackSubject(app, version, turkish))
                + "&body=" + Uri.EscapeDataString(FeedbackBody(app, version, turkish));
        }

        /// <summary>True if Windows has an app registered for mailto: links.</summary>
        public static bool HasMailApp()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\mailto\UserChoice"))
                    if (k != null && !string.IsNullOrEmpty(k.GetValue("ProgId") as string)) return true;
                using (var k = Registry.ClassesRoot.OpenSubKey(@"mailto\shell\open\command"))
                    return k != null && !string.IsNullOrEmpty(k.GetValue("") as string);
            }
            catch { return false; }
        }

        /// <summary>Opens a URL (mailto:, https:) with the system handler. False if nothing handled it.</summary>
        public static bool OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return true; }
            catch { return false; }
        }

        // ------------------------------------------------------------------ Buy me a coffee

        /// <summary>
        /// OFF until Onur opens the account. When it goes live: set the URL, flip this to true, release. Every app hides its
        /// coffee button while this is false (the button and its design stay in the code, ready).
        /// </summary>
        public static readonly bool CoffeeEnabled = false;
        public static readonly string CoffeeUrl = "";   // e.g. "https://buymeacoffee.com/<account>"
    }
}
