// Creaps update check: reference implementation shared by all Creaps apps. Copy this file into the app unchanged.
//
// - C# 5 compatible (Bridge builds with csc), only BCL types: HttpWebRequest and a tiny JSON reader.
// - Works on .NET Framework 4.7.2+/4.8 and .NET 10.
// - Sends nothing but the request itself: Accept and User-Agent "Creaps-<Name>/<version>". No IDs, no telemetry.
//
// Typical use (the UI around it is the app's own):
//
//   var app = UpdateCheck.FindInstalled(AppDomain.CurrentDomain.BaseDirectory);   // null for a dev build: hide the button
//   if (app != null && UpdateCheck.ShouldCheckAutomatically(settings.LastUpdateCheckUtc, settings.AutoUpdateCheck))
//   {
//       var info = UpdateCheck.CheckLatest(app);          // call on a background thread
//       settings.LastUpdateCheckUtc = DateTime.UtcNow;
//       if (info.Status == UpdateStatus.Available && info.Version != settings.SkippedVersion)
//           ShowNotification(info.Version, info.Notes(lang));   // "Update" -> UpdateCheck.LaunchUpdate(app, info.Version, true)
//   }
//
// See CreapsInstaller\docs\INTEGRATION.md, "How to use updates in an app".
#if NET5_0_OR_GREATER
#pragma warning disable SYSLIB0014 // HttpWebRequest: kept on purpose so the same file builds on .NET Framework 4.8
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Creaps.Updates
{
    public enum UpdateStatus
    {
        /// <summary>The latest release is this version or older.</summary>
        UpToDate,
        /// <summary>A newer release with a valid Setup.exe and .sha256 exists.</summary>
        Available,
        /// <summary>404: the repo or its releases don't exist (yet), or the repo is private.</summary>
        NotFound,
        /// <summary>403/429: GitHub's rate limit. Try again later.</summary>
        RateLimited,
        /// <summary>No connection, DNS failure, timeout.</summary>
        Offline,
        /// <summary>Anything else: unexpected answer, missing asset, bad URL. Message says what.</summary>
        Failed
    }

    public sealed class UpdateInfo
    {
        public UpdateStatus Status;
        /// <summary>Version of the release found, without the leading "v".</summary>
        public string Version;
        public string Title;
        public string NotesEnglish;
        public string NotesTurkish;
        public string SetupUrl;
        public string ShaUrl;
        public string SetupName;
        public long SetupSize;
        /// <summary>English diagnostic text for logs (not for the UI).</summary>
        public string Message;

        /// <summary>Release notes in "en" or "tr" (falls back to English when there is no Turkish section).</summary>
        public string Notes(string lang)
        {
            if (lang == "tr" && !string.IsNullOrEmpty(NotesTurkish)) return NotesTurkish;
            return NotesEnglish ?? "";
        }
    }

    /// <summary>What the installer wrote next to the app (CreapsSetup.json).</summary>
    public sealed class InstalledApp
    {
        public string Id;
        public string Name;
        public string Version;
        public string Exe;
        public string UpdateRepo;
        public string Folder;
        public string SetupExe;
        /// <summary>Set only for test installs (/sandbox); passed on to the updater.</summary>
        public string Sandbox;
    }

    public static class UpdateCheck
    {
        /// <summary>GitHub API. Tests point this (and DownloadBase) at a local fake server.</summary>
        public static string ApiBase = "https://api.github.com";
        /// <summary>Release assets must live under DownloadBase/&lt;owner&gt;/&lt;repo&gt;/releases/download/.</summary>
        public static string DownloadBase = "https://github.com";
        public static int TimeoutMs = 15000;
        /// <summary>At most one automatic check per this many hours.</summary>
        public static double AutoCheckHours = 24;

        const string TurkishHeading = "## T\u00FCrk\u00E7e";

        static UpdateCheck()
        {
#if !NET5_0_OR_GREATER
            // .NET Framework: make sure TLS 1.2 is on (GitHub requires it).
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
#endif
        }

        /// <summary>The installed copy in this folder, or null (a dev build has no CreapsSetup.exe next to it).</summary>
        public static InstalledApp FindInstalled(string appFolder)
        {
            try
            {
                string setup = Path.Combine(appFolder, "CreapsSetup.exe");
                string info = Path.Combine(appFolder, "CreapsSetup.json");
                if (!File.Exists(setup) || !File.Exists(info)) return null;
                var o = ParseJson(File.ReadAllText(info, Encoding.UTF8)) as Dictionary<string, object>;
                if (o == null) return null;
                var app = new InstalledApp();
                app.Id = Str(o, "id"); app.Name = Str(o, "name"); app.Version = Str(o, "version");
                app.Exe = Str(o, "exe"); app.UpdateRepo = Str(o, "updateRepo"); app.Sandbox = Str(o, "sandbox");
                app.Folder = appFolder; app.SetupExe = setup;
                return string.IsNullOrEmpty(app.Name) || string.IsNullOrEmpty(app.Version) ? null : app;
            }
            catch { return null; }
        }

        /// <summary>True when an automatic check is due: enabled and the last one was over 24 hours ago (or never).</summary>
        public static bool ShouldCheckAutomatically(DateTime lastCheckUtc, bool enabled)
        {
            if (!enabled) return false;
            return lastCheckUtc == DateTime.MinValue || (DateTime.UtcNow - lastCheckUtc).TotalHours >= AutoCheckHours || lastCheckUtc > DateTime.UtcNow;
        }

        public static UpdateInfo CheckLatest(InstalledApp app)
        {
            if (app == null || string.IsNullOrEmpty(app.UpdateRepo)) return Fail(UpdateStatus.NotFound, "No update repo for this app.");
            return CheckLatest(app.UpdateRepo, app.Name, app.Version);
        }

        /// <summary>Asks GitHub for the latest release (drafts and pre-releases are never "latest").</summary>
        public static UpdateInfo CheckLatest(string repo, string appName, string currentVersion)
        {
            var r = ReadRelease(repo, appName, currentVersion, "releases/latest");
            if (r.Status == UpdateStatus.Available && CompareVersions(r.Version, currentVersion) <= 0)
            {
                r.Status = UpdateStatus.UpToDate;
                r.Message = "Latest release " + r.Version + " is not newer than " + currentVersion + ".";
            }
            return r;
        }

        /// <summary>A specific release ("v" + version). Used by the installer to apply an update.</summary>
        public static UpdateInfo CheckVersion(string repo, string appName, string currentVersion, string version)
        {
            var r = ReadRelease(repo, appName, currentVersion, "releases/tags/v" + Uri.EscapeDataString(TrimV(version)));
            if (r.Status == UpdateStatus.Available && CompareVersions(r.Version, version) != 0)
                return Fail(UpdateStatus.Failed, "Release tag doesn't match the requested version " + version + ".");
            return r;
        }

        static UpdateInfo ReadRelease(string repo, string appName, string currentVersion, string path)
        {
            if (!IsRepo(repo)) return Fail(UpdateStatus.Failed, "Not an owner/repo: " + repo);
            int status;
            string body;
            try { body = Get(ApiBase.TrimEnd('/') + "/repos/" + repo + "/" + path, "application/vnd.github+json", UserAgent(appName, currentVersion), out status); }
            catch (WebException e) { return FromWebException(e); }
            catch (Exception e) { return Fail(UpdateStatus.Failed, e.Message); }

            Dictionary<string, object> rel;
            try { rel = ParseJson(body) as Dictionary<string, object>; }
            catch (Exception e) { return Fail(UpdateStatus.Failed, "Bad JSON from GitHub: " + e.Message); }
            if (rel == null) return Fail(UpdateStatus.Failed, "Bad JSON from GitHub.");
            if (Bool(rel, "draft") || Bool(rel, "prerelease")) return Fail(UpdateStatus.NotFound, "Only a draft or pre-release exists.");

            string tag = Str(rel, "tag_name");
            if (string.IsNullOrEmpty(tag) || !tag.StartsWith("v")) return Fail(UpdateStatus.Failed, "Unexpected tag: " + tag);
            var info = new UpdateInfo();
            info.Version = TrimV(tag);
            info.Title = Str(rel, "name");
            SplitNotes(Str(rel, "body") ?? "", out info.NotesEnglish, out info.NotesTurkish);

            info.SetupName = appName + "-" + info.Version + "-Setup.exe";
            var assets = rel.ContainsKey("assets") ? rel["assets"] as List<object> : null;
            if (assets != null)
            {
                foreach (object a in assets)
                {
                    var asset = a as Dictionary<string, object>;
                    if (asset == null) continue;
                    string name = Str(asset, "name");
                    if (string.Equals(name, info.SetupName, StringComparison.OrdinalIgnoreCase))
                    {
                        info.SetupUrl = Str(asset, "browser_download_url");
                        info.SetupSize = (long)Num(asset, "size");
                    }
                    else if (string.Equals(name, info.SetupName + ".sha256", StringComparison.OrdinalIgnoreCase))
                        info.ShaUrl = Str(asset, "browser_download_url");
                }
            }
            if (info.SetupUrl == null || info.ShaUrl == null)
                return Fail(UpdateStatus.Failed, "Release " + tag + " has no " + info.SetupName + (info.SetupUrl == null ? "" : ".sha256") + " asset.");
            if (!BelongsToRepo(info.SetupUrl, repo) || !BelongsToRepo(info.ShaUrl, repo))
                return Fail(UpdateStatus.Failed, "Asset URL is not a release download of " + repo + ".");
            info.Status = UpdateStatus.Available;
            info.Message = "Release " + info.Version + " found.";
            return info;
        }

        /// <summary>Starts CreapsSetup.exe to download, verify and install the version, then (optionally) restart the app.</summary>
        public static bool LaunchUpdate(InstalledApp app, string version, bool relaunch)
        {
            if (app == null || !File.Exists(app.SetupExe) || !IsRepo(app.UpdateRepo)) return false;
            var args = new StringBuilder();
            args.Append("--update --repo ").Append(app.UpdateRepo).Append(" --version ").Append(TrimV(version));
            if (relaunch) args.Append(" --relaunch");
            if (!string.IsNullOrEmpty(app.Sandbox)) args.Append(" \"/sandbox=").Append(app.Sandbox).Append('"');
            try
            {
                var psi = new ProcessStartInfo(app.SetupExe, args.ToString());
                psi.UseShellExecute = false;
                psi.WorkingDirectory = app.Folder;
                Process.Start(psi).Dispose();
                return true;
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- versions, hashes, notes

        /// <summary>Compares "1.2.3" style versions (leading "v" and "-suffix" ignored). Negative: a is older.</summary>
        public static int CompareVersions(string a, string b)
        {
            int[] x = Parts(a), y = Parts(b);
            for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
            {
                int p = i < x.Length ? x[i] : 0, q = i < y.Length ? y[i] : 0;
                if (p != q) return p < q ? -1 : 1;
            }
            return 0;
        }

        static int[] Parts(string v)
        {
            v = TrimV(v ?? "");
            int dash = v.IndexOfAny(new[] { '-', '+' });
            if (dash >= 0) v = v.Substring(0, dash);
            var s = v.Split('.');
            var r = new int[s.Length];
            for (int i = 0; i < s.Length; i++) int.TryParse(s[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out r[i]);
            return r;
        }

        static string TrimV(string v) { return v.StartsWith("v") || v.StartsWith("V") ? v.Substring(1) : v; }

        /// <summary>Lowercase hex SHA-256 of a file.</summary>
        public static string HexSha256(string file)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>The hash for fileName in a sha256sum-style text ("hex  name"), or null.</summary>
        public static string ExpectedHash(string shaText, string fileName)
        {
            foreach (string raw in (shaText ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length < 64) continue;
                string hex = line.Substring(0, 64).ToLowerInvariant();
                for (int i = 0; i < 64; i++) if ("0123456789abcdef".IndexOf(hex[i]) < 0) { hex = null; break; }
                if (hex == null) continue;
                string name = line.Substring(64).Trim().TrimStart('*');
                if (name.Length == 0 || string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase)) return hex;
            }
            return null;
        }

        static void SplitNotes(string body, out string en, out string tr)
        {
            body = body.Replace("\r\n", "\n");
            int i = body.IndexOf(TurkishHeading, StringComparison.Ordinal);
            if (i < 0) { en = body.Trim(); tr = null; return; }
            en = body.Substring(0, i).Trim();
            tr = body.Substring(i + TurkishHeading.Length).Trim();
        }

        // ---------------------------------------------------------------- HTTP

        static string UserAgent(string appName, string version) { return "Creaps-" + appName + "/" + (version ?? "0"); }

        static bool IsRepo(string repo)
        {
            if (string.IsNullOrEmpty(repo)) return false;
            var p = repo.Split('/');
            if (p.Length != 2 || p[0].Length == 0 || p[1].Length == 0) return false;
            foreach (char c in repo) if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == '/')) return false;
            return true;
        }

        /// <summary>The asset must be a release download of exactly this repo, over HTTPS (or the test server).</summary>
        public static bool BelongsToRepo(string url, string repo)
        {
            if (string.IsNullOrEmpty(url)) return false;
            string prefix = DownloadBase.TrimEnd('/') + "/" + repo + "/releases/download/";
            if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || IsLoopbackTestServer();
        }

        /// <summary>Plain HTTP is accepted only from a local test server.</summary>
        static bool IsLoopbackTestServer()
        {
            return DownloadBase.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) || DownloadBase.StartsWith("http://localhost:", StringComparison.Ordinal);
        }

        static string Get(string url, string accept, string userAgent, out int status)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Accept = accept;
            req.UserAgent = userAgent;
            req.Timeout = TimeoutMs;
            req.ReadWriteTimeout = TimeoutMs;
            req.AllowAutoRedirect = true;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                status = (int)resp.StatusCode;
                return r.ReadToEnd();
            }
        }

        /// <summary>Downloads url to file. progress(received, total or -1); return true from cancel() to stop.</summary>
        public static void Download(string url, string file, string userAgent, Action<long, long> progress, Func<bool> cancel)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = userAgent;
            req.Accept = "application/octet-stream";
            req.Timeout = TimeoutMs * 2;
            req.ReadWriteTimeout = TimeoutMs * 2;
            req.AllowAutoRedirect = true;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                // Redirects (GitHub sends assets via its CDN) must stay on HTTPS.
                if (resp.ResponseUri.Scheme != "https" && !IsLoopbackTestServer())
                    throw new IOException("The download was redirected away from HTTPS.");
                long total = resp.ContentLength, got = 0;
                using (var src = resp.GetResponseStream())
                using (var dst = File.Create(file))
                {
                    var buf = new byte[81920];
                    int n;
                    var sw = Stopwatch.StartNew();
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (cancel != null && cancel()) throw new OperationCanceledException();
                        dst.Write(buf, 0, n);
                        got += n;
                        if (progress != null && sw.ElapsedMilliseconds > 80) { progress(got, total); sw.Reset(); sw.Start(); }
                    }
                }
                if (progress != null) progress(got, total);
                if (total > 0 && got != total) throw new IOException("The download was cut off.");
            }
        }

        static UpdateInfo FromWebException(WebException e)
        {
            var resp = e.Response as HttpWebResponse;
            if (resp == null) return Fail(UpdateStatus.Offline, e.Status + ": " + e.Message);
            int code = (int)resp.StatusCode;
            resp.Close();
            if (code == 404) return Fail(UpdateStatus.NotFound, "404: no such repo or release (or the repo is private).");
            if (code == 403 || code == 429) return Fail(UpdateStatus.RateLimited, code + ": GitHub rate limit.");
            return Fail(UpdateStatus.Failed, "HTTP " + code + ".");
        }

        static UpdateInfo Fail(UpdateStatus s, string message)
        {
            var i = new UpdateInfo();
            i.Status = s;
            i.Message = message;
            return i;
        }

        // ---------------------------------------------------------------- tiny JSON reader

        /// <summary>Parses JSON into Dictionary&lt;string, object&gt;, List&lt;object&gt;, string, double, bool or null.</summary>
        public static object ParseJson(string json)
        {
            int i = 0;
            object v = Value(json, ref i);
            Skip(json, ref i);
            if (i != json.Length) throw new FormatException("Unexpected text after JSON at " + i);
            return v;
        }

        static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            if (i >= s.Length) throw new FormatException("Unexpected end of JSON");
            char c = s[i];
            if (c == '{')
            {
                var o = new Dictionary<string, object>(StringComparer.Ordinal);
                i++; Skip(s, ref i);
                if (s[i] == '}') { i++; return o; }
                while (true)
                {
                    Skip(s, ref i);
                    string key = String(s, ref i);
                    Skip(s, ref i);
                    if (s[i] != ':') throw new FormatException("Expected ':' at " + i);
                    i++;
                    o[key] = Value(s, ref i);
                    Skip(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return o; }
                    throw new FormatException("Expected ',' or '}' at " + i);
                }
            }
            if (c == '[')
            {
                var a = new List<object>();
                i++; Skip(s, ref i);
                if (s[i] == ']') { i++; return a; }
                while (true)
                {
                    a.Add(Value(s, ref i));
                    Skip(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return a; }
                    throw new FormatException("Expected ',' or ']' at " + i);
                }
            }
            if (c == '"') return String(s, ref i);
            if (Word(s, ref i, "true")) return true;
            if (Word(s, ref i, "false")) return false;
            if (Word(s, ref i, "null")) return null;
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (start == i) throw new FormatException("Unexpected character at " + i);
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        static string String(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("Expected '\"' at " + i);
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u': sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
        }

        static bool Word(string s, ref int i, string w)
        {
            if (string.CompareOrdinal(s, i, w, 0, w.Length) != 0) return false;
            i += w.Length;
            return true;
        }

        static void Skip(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static string Str(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) ? v as string : null; }
        static bool Bool(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) && v is bool && (bool)v; }
        static double Num(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) && v is double ? (double)v : 0; }
    }
}
