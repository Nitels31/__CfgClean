// CfgClean v3 - user interface localization.
//
// Only the WinForms interface is localized. Console output, log lines and the text
// reports always use L.E(), which reads the English catalog regardless of the
// selected UI language.
//
// Every string lives in a separate JSON file (lang/en.json, uk.json, de.json, pl.json),
// merged in this order (later sources override earlier ones):
//   * the embedded copy inside CfgClean.exe (so a single .exe still works);
//   * then the copy next to CfgClean.exe (lang/*.json), so it can be edited without a rebuild;
//   * then %APPDATA%\CfgClean\lang\*.json, so a user can override a shipped translation.
// A malformed file is reported in L.LoadIssues and the next source is tried.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

internal enum UiLanguage
{
    Auto = 0,
    English = 1,
    Ukrainian = 2,
    German = 3,
    Polish = 4,
}

internal static class L
{
    private static readonly string[] Codes = { "auto", "en", "uk", "de", "pl" };
    private static readonly string[] LanguageCodes = { "en", "uk", "de", "pl" };

    private static readonly Dictionary<string, Dictionary<string, string>> Catalog =
        new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

    private static readonly List<string> Issues = new List<string>();
    private static readonly object LoadLock = new object();
    private static bool _loaded;

    private static UiLanguage _current = UiLanguage.English;
    private static string _resolved = "en";

    public static UiLanguage Current => _current;
    public static string ResolvedCode => _resolved;

    public static IReadOnlyList<string> LoadIssues
    {
        get { EnsureLoaded(); return Issues; }
    }

    public static string Code(UiLanguage language) => Codes[(int)language];

    public static UiLanguage Parse(string? code)
    {
        switch ((code ?? "auto").Trim().ToLowerInvariant())
        {
            case "en": return UiLanguage.English;
            case "uk": return UiLanguage.Ukrainian;
            case "de": return UiLanguage.German;
            case "pl": return UiLanguage.Polish;
            default: return UiLanguage.Auto;
        }
    }

    public static void Set(UiLanguage language)
    {
        EnsureLoaded();
        _current = language;
        _resolved = ResolveCode(language);
    }

    public static string T(string key) => Get(key, _resolved);

    public static string T(string key, UiLanguage language) => Get(key, ResolveCode(language));

    // Console output, logs and reports are always English, independent of the UI language.
    public static string E(string key) => Get(key, "en");

    private static string Get(string key, string code)
    {
        EnsureLoaded();
        if (Catalog.TryGetValue(code, out var map) && map.TryGetValue(key, out var value)) return value;
        if (Catalog.TryGetValue("en", out var en) && en.TryGetValue(key, out var fallback)) return fallback;
        return key;
    }

    private static string ResolveCode(UiLanguage language)
    {
        if (language == UiLanguage.Auto) return DetectSystemLanguage();
        int index = (int)language;
        return index >= 1 && index < Codes.Length ? Codes[index] : "en";
    }

    private static string DetectSystemLanguage()
    {
        // The project builds with InvariantGlobalization, so CultureInfo may be the invariant
        // culture here. Try it first, then ask Windows for the user's UI language.
        try
        {
            string code = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
            if (code == "uk" || code == "de" || code == "pl" || code == "en") return code;
        }
        catch
        {
        }

        try
        {
            switch (GetUserDefaultUILanguage() & 0x3FF)
            {
                case 0x22: return "uk"; // LANG_UKRAINIAN
                case 0x07: return "de"; // LANG_GERMAN
                case 0x15: return "pl"; // LANG_POLISH
                case 0x09: return "en"; // LANG_ENGLISH
            }
        }
        catch
        {
        }

        return "en";
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (LoadLock)
        {
            if (_loaded) return;
            foreach (string code in LanguageCodes)
            {
                var map = LoadMap(code);
                if (map != null && map.Count > 0)
                {
                    Catalog[code] = map;
                }
                else
                {
                    Issues.Add(code + ".json: no strings loaded");
                }
            }
            _loaded = true;
        }
    }

    private static Dictionary<string, string>? LoadMap(string code)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            using var stream = typeof(L).Assembly.GetManifestResourceStream("CfgClean.lang." + code + ".json");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                Apply(map, reader.ReadToEnd());
            }
        }
        catch (Exception ex)
        {
            Issues.Add("embedded " + code + ".json: " + ex.Message);
        }

        foreach (string path in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "lang", code + ".json"),
                     Path.Combine(Settings.FolderPath, "lang", code + ".json"),
                 })
        {
            if (!File.Exists(path)) continue;
            try
            {
                Apply(map, File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                Issues.Add(path + ": " + ex.Message + " (the built-in copy is used)");
            }
        }

        return map;
    }

    private static void Apply(Dictionary<string, string> map, string json)
    {
        foreach (var pair in ParseMap(json))
            map[pair.Key] = pair.Value;
    }

    private static Dictionary<string, string> ParseMap(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("the JSON root must be an object");

        // Accept both { "strings": { ... } } and a flat key/value object.
        JsonElement strings = root;
        if (root.TryGetProperty("strings", out var nested) && nested.ValueKind == JsonValueKind.Object)
            strings = nested;

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in strings.EnumerateObject())
        {
            if (property.Name.StartsWith('_')) continue;
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            string? value = property.Value.GetString();
            if (value != null) map[property.Name] = value;
        }
        return map;
    }
}
