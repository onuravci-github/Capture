using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Capture;

/// <summary>An answer "no" of the recording engine. Code: see Engine/PROTOCOL.md.</summary>
public sealed class EngineException(string code, string message) : Exception(message) { public string Code { get; } = code; }

/// <summary>
/// The client of capture-helper (Engine/CaptureHelper.swift), which records screen and sound. The helper starts with the first
/// request and ends with the app; if it dies, open requests fail and the next one starts it again.
/// </summary>
public static class Engine
{
    static readonly object Gate = new();
    static readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> Open = new();
    static Process process;
    static int lastId;

    /// <summary>macOS ended the running capture by itself (code, message). Not on the UI thread.</summary>
    public static event Action<string, string> Stopped;
    /// <summary>The Mac can't keep up: pictures a second it manages, and wanted. Not on the UI thread.</summary>
    public static event Action<int, int> Slow;
    /// <summary>The helper is gone (crashed or was killed). Not on the UI thread.</summary>
    public static event Action Died;

#if LOCAL_TESTS
    /// <summary>Tests only: another program that speaks the protocol (Mac/FakeHelper.cs).</summary>
    internal static (string exe, string args)? TestHelper;
#endif

    static (string exe, string args) Command()
    {
#if LOCAL_TESTS
        if (TestHelper is { } t) return t;
#endif
        return (Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Helpers", "capture-helper")), "");
    }

    static Process Running()
    {
        lock (Gate)
        {
            if (process is { HasExited: false }) return process;
            var (exe, args) = Command();
            if (!File.Exists(exe)) throw new EngineException("noHelper", "capture-helper not found: " + exe);
            var utf8 = new UTF8Encoding(false);
            var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
            });
            process = p;
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log.Write("helper: " + e.Data); };
            p.BeginErrorReadLine();
            _ = Task.Run(() => Read(p));
            Log.Write("Recording engine started: " + exe);
            return p;
        }
    }

    static void Read(Process p)
    {
        try
        {
            string line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                JsonElement o;
                try { using var doc = JsonDocument.Parse(line); o = doc.RootElement.Clone(); } catch (JsonException) { continue; }
                if (o.TryGetProperty("id", out var id))
                {
                    if (!Open.TryRemove(id.GetInt32(), out var waiting)) continue;
                    if (o.TryGetProperty("ok", out var ok) && ok.GetBoolean()) waiting.TrySetResult(o);
                    else waiting.TrySetException(new EngineException(Text(o, "code"), Text(o, "message")));
                }
                else if (Text(o, "event") == "slow") Slow?.Invoke((int)Number(o, "fps"), (int)Number(o, "wanted"));
                else if (Text(o, "event") == "stopped") Stopped?.Invoke(Text(o, "code"), Text(o, "message"));
            }
        }
        catch (Exception e) { Log.Write("Recording engine: " + e.Message); }
        bool current;
        lock (Gate) { current = process == p; if (current) process = null; }
        if (!current) return;
        foreach (var k in Open.Keys.ToList()) if (Open.TryRemove(k, out var w)) w.TrySetException(new EngineException("helperGone", "The recording engine stopped"));
        Log.Write("Recording engine ended.");
        Died?.Invoke();
    }

    /// <summary>A request is waiting for its answer (for example while macOS shows a question).</summary>
    public static bool Waiting => !Open.IsEmpty;

    /// <summary>Sends one request and waits for its answer. Throws EngineException.</summary>
    public static async Task<JsonElement> Call(string cmd, Dictionary<string, object> args = null, int timeoutMs = 30000)
    {
        var o = new Dictionary<string, object>(args ?? new()) { ["cmd"] = cmd };
        int id = Interlocked.Increment(ref lastId);
        o["id"] = id;
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Open[id] = answer;
        try
        {
            await Task.Run(() =>
            {
                var p = Running();
                lock (Gate) { p.StandardInput.Write(JsonSerializer.Serialize(o) + "\n"); p.StandardInput.Flush(); }
            });
            return await answer.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (TimeoutException) { throw new EngineException("timeout", $"The recording engine did not answer ({cmd})"); }
        catch (IOException e) { throw new EngineException("helperGone", e.Message); }
        finally { Open.TryRemove(id, out _); }
    }

    /// <summary>
    /// Ends the helper. Also used before asking for the permissions again: macOS tells a running program only what was true when it
    /// started, a new one learns about the switch the user just turned on.
    /// </summary>
    public static void Restart()
    {
        Process p;
        lock (Gate) { p = process; process = null; }
        if (p == null) return;
        foreach (var k in Open.Keys.ToList()) if (Open.TryRemove(k, out var w)) w.TrySetException(new EngineException("helperGone", "The recording engine was restarted"));
        try { p.StandardInput.Close(); } catch { }
        _ = Task.Run(() => { try { if (!p.WaitForExit(8000)) p.Kill(true); p.Dispose(); } catch { } });
    }

    public static string Text(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
    public static double Number(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    public static bool Flag(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
    public static IEnumerable<JsonElement> List(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
}

/// <summary>What macOS lets Capture do.</summary>
public enum Access { Granted, Denied, Ask }

/// <summary>Screen Recording and Microphone permissions, and the way to System Settings.</summary>
public static class Permissions
{
    public static bool Known { get; private set; }
    public static bool Screen { get; private set; } = true;
    public static Access Mic { get; private set; } = Access.Granted;
    /// <summary>It was allowed before the last update. Without an Apple certificate every version is a new app to macOS: the switch in System Settings still looks on, but belongs to the old one.</summary>
    public static bool Lost { get; private set; }
    /// <summary>Raised on the UI thread after a check.</summary>
    public static event Action Changed;

    static void Take(JsonElement o)
    {
        Screen = Engine.Flag(o, "screen");
        Mic = Engine.Text(o, "mic") switch { "granted" => Access.Granted, "ask" => Access.Ask, _ => Access.Denied };
        Known = true;
        if (App.Me?.S is { } s && (Screen && (!s.HadScreenAccess || s.LastVersion != MacUpdate.Version) || !Screen && s.HadScreenAccess))
        {
            Lost = !Screen && s.LastVersion != MacUpdate.Version;
            s.HadScreenAccess = Screen || Lost;   // stays until it is allowed again
            if (Screen) s.LastVersion = MacUpdate.Version;
            s.Save();
        }
        if (Screen) Lost = false;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    /// <summary>Asks macOS. A missing permission is asked again with a fresh helper, because a running one doesn't see the change.</summary>
    public static async Task Check()
    {
        try
        {
            if (Known && (!Screen || Mic == Access.Denied) && App.Me?.Session == null && !Engine.Waiting) Engine.Restart();
            Take(await Engine.Call("permissions"));
        }
        catch (EngineException e) { Log.Write("Permissions: " + e.Message); }
    }

    /// <summary>macOS' own question (it only appears the first time) and an entry for Capture in System Settings.</summary>
    public static async Task AskScreen()
    {
        try { await Engine.Call("askScreen", null, 60000); } catch (EngineException e) { Log.Write("Permissions: " + e.Message); }
        await Check();
    }

    /// <summary>
    /// After an update: removes the entries of the old version from macOS' lists (only Capture's own) and asks again. If the tool
    /// refuses, the text next to the button says how to do it by hand.
    /// </summary>
    public static async Task Renew()
    {
        foreach (var list in new[] { "ScreenCapture", "Microphone" })
        {
            var (exit, output) = await Files.Tool("/usr/bin/tccutil", 15_000, "reset", list, AppPaths.AppId);
            Log.Write($"Permission entry {list} removed: {exit} {output.Trim()}");
        }
        Engine.Restart();
        await AskScreen();
    }

    public static async Task AskMic()
    {
        try { Take(await Engine.Call("askMic", null, 130000)); } catch (EngineException e) { Log.Write("Permissions: " + e.Message); }
    }

    public static void OpenScreenSettings() => Files.OpenUrl("x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture");
    public static void OpenMicSettings() => Files.OpenUrl("x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone");
}
