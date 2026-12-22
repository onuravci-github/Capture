using System.Globalization;
using System.IO;
using System.Reflection;
#if !MAC
using System.Windows.Markup;
#endif

namespace Capture;

/// <summary>
/// EN/TR strings. Language files: Localization\Strings.en.txt / Strings.tr.txt (embedded resources).
/// Format: UTF-8, one key=value per line; \n new line, # comment. A missing key falls back to English, then to the key.
/// </summary>
public static class Loc
{
    public static string Lang { get; private set; } = "en";
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-US");
    static Dictionary<string, string> cur = new(), en = new();
    static readonly HashSet<string> missing = new();

    /// <summary>"tr" if the Windows language is Turkish, otherwise "en".</summary>
    public static string Detect() => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr" ? "tr" : "en";

    /// <summary>lang: "en", "tr" or null/empty (= by the Windows language).</summary>
    public static void Init(string lang)
    {
        if (lang is not ("en" or "tr")) lang = Detect();
        en = Load("en");
        cur = lang == "en" ? en : Load(lang);
        Lang = lang;
        Culture = CultureInfo.GetCultureInfo(lang == "tr" ? "tr-TR" : "en-US");
        CultureInfo.DefaultThreadCurrentUICulture = Culture;
        Thread.CurrentThread.CurrentUICulture = Culture;
    }

    static Dictionary<string, string> Load(string lang)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        ReadInto(d, $"Strings.{lang}.txt");
#if MAC
        ReadInto(d, $"Strings.mac.{lang}.txt");   // Finder, menu bar, ⌘… instead of the Windows words
#endif
        return d;
    }

    static void ReadInto(Dictionary<string, string> d, string resource)
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
            if (s == null) return;
            using var r = new StreamReader(s, System.Text.Encoding.UTF8);
            string line;
            while ((line = r.ReadLine()) != null)
            {
                if (line.Length == 0 || line[0] == '#') continue;
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                d[line[..i].Trim()] = line[(i + 1)..].Replace("\\n", "\n");
            }
        }
        catch (Exception e) { Log.Write("language file: " + e.Message); }
    }

    /// <summary>Keys requested in this session but missing from the files (test check).</summary>
    public static IReadOnlyCollection<string> MissingKeys { get { lock (missing) return missing.ToList(); } }

    /// <summary>The language's own name ("English", the Turkish name), read from that language's file.</summary>
    public static string LanguageName(string lang) => Load(lang).TryGetValue("lang.name", out var n) ? n : lang;

    public static bool Has(string key) => cur.ContainsKey(key) || en.ContainsKey(key);

    public static string T(string key)
    {
        if (key == null) return "";
        if (cur.TryGetValue(key, out var v) || en.TryGetValue(key, out v)) return v;
        lock (missing) if (missing.Add(key)) Log.Write("missing string: " + key);
        return key;
    }

    public static string F(string key, params object[] args)
    {
        try { return string.Format(Culture, T(key), args); }
        catch (FormatException) { Log.Write("format error: " + key); return T(key); }
    }

    public static string Upper(string s) => s?.ToUpper(Culture);

    /// <summary>Test/check: key differences between the two language files.</summary>
    public static (List<string> onlyEn, List<string> onlyTr) Diff()
    {
        var e = Load("en"); var t = Load("tr");
        return (e.Keys.Except(t.Keys).ToList(), t.Keys.Except(e.Keys).ToList());
    }

    /// <summary>Test/check: all keys in a file.</summary>
    public static IReadOnlyCollection<string> Keys(string lang) => Load(lang).Keys;
}

#if !MAC
/// <summary>XAML: {l:T key}  (xmlns:l="clr-namespace:Capture")</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) { Key = key; }
    [ConstructorArgument("key")] public string Key { get; set; }
    public override object ProvideValue(IServiceProvider sp) => Loc.T(Key);
}
#endif
