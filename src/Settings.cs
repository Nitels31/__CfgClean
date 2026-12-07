// CfgClean v3 - persistent user settings (language, log, progress, console and cleaning defaults).
//
// The file is small and human-readable, so it can be edited by hand as well:
//   %APPDATA%\CfgClean\settings.json
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

internal enum LogDetail
{
    Off = 0,
    Errors = 1,
    Normal = 2,
    Verbose = 3,
}

internal enum UnityMode
{
    Auto = 0,
    On = 1,
    Off = 2,
}

internal enum ThemeMode
{
    Light = 0,
    Dark = 1,
}

internal sealed class Settings
{
    // UiLanguage.Auto follows the Windows UI language.
    public UiLanguage Language { get; set; } = UiLanguage.Auto;

    // Light or dark colors for the picker and settings windows.
    public ThemeMode Theme { get; set; } = ThemeMode.Light;

    // Off: no per-file log lines, Errors: errors only, Normal: errors + warnings,
    // Verbose: everything, including one line per processed file.
    public LogDetail Log { get; set; } = LogDetail.Normal;

    // Console progress interval: 1 = every file, 100, 1000, 0 = only at the end.
    public int Progress { get; set; } = 1000;

    // The interactive (picker) mode can hide its console window; CLI mode never hides it.
    public bool ShowConsole { get; set; } = true;

    // Unity mode: Auto detects ProjectSettings/, Library/ or .meta coverage.
    public UnityMode Unity { get; set; } = UnityMode.Auto;

    // Defaults for the transform mode. CLI flags override them for a single run.
    // Fast is the speed switch: it only performs loop unflattening/state machines.
    public bool Fast { get; set; }

    // Individual function groups (all on by default). Unity may additionally
    // disable dead-code removal; see UnityRemoveDeadCode.
    public bool StateMachine { get; set; } = true;
    public bool ConstFolding { get; set; } = true;
    public bool Readability { get; set; } = true;
    public bool RangeFolding { get; set; } = true;

    public bool Proxy { get; set; } = true;
    public bool ConstLocals { get; set; } = true;
    public bool DeadCode { get; set; } = true;
    public bool VerifyIdempotent { get; set; } = true;
    public bool JsonReport { get; set; } = true;
    public bool Diff { get; set; }
    public bool Compact { get; set; }
    public bool CopyUnchanged { get; set; }

    // 0 = use the CPU count (capped at 16).
    public int Threads { get; set; }
    public int TimeoutSec { get; set; } = 40;
    public int MaxMb { get; set; } = 20;

    // Optional glob filters for .cs files, comma or semicolon separated.
    public string IncludePatterns { get; set; } = "";
    public string ExcludePatterns { get; set; } = "";

    // Unity projects are conservative: dead-code removal is off unless this is enabled.
    public bool UnityRemoveDeadCode { get; set; }

    [JsonIgnore]
    public static Settings Current { get; private set; } = new Settings();

    public static string FolderPath
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("CFGCLEAN_SETTINGS_DIR");
            return string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CfgClean")
                : Path.GetFullPath(custom.Trim());
        }
    }

    public static string FilePath => Path.Combine(FolderPath, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    // Loads the settings, falling back to the defaults on any problem. Never throws:
    // a corrupt settings file must not prevent the tool from starting.
    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<Settings>(json, JsonOptions);
                if (loaded != null) Current = loaded;
            }
        }
        catch
        {
            Current = new Settings();
        }

        Normalize(Current);
        L.Set(Current.Language);
        return Current;
    }

    public void Save()
    {
        Normalize(this);
        try
        {
            Directory.CreateDirectory(FolderPath);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // Settings are a convenience; a read-only profile must not break cleaning.
        }
    }

    public void ApplyLanguage() => L.Set(Language);

    public static void Normalize(Settings s)
    {
        if (!Enum.IsDefined(typeof(UiLanguage), s.Language)) s.Language = UiLanguage.Auto;
        if (!Enum.IsDefined(typeof(LogDetail), s.Log)) s.Log = LogDetail.Normal;
        if (!Enum.IsDefined(typeof(UnityMode), s.Unity)) s.Unity = UnityMode.Auto;
        if (!Enum.IsDefined(typeof(ThemeMode), s.Theme)) s.Theme = ThemeMode.Light;
        if (s.Progress != 0 && s.Progress != 1 && s.Progress != 100 && s.Progress != 1000)
            s.Progress = 1000;

        s.Threads = Math.Clamp(s.Threads, 0, 64);
        s.TimeoutSec = Math.Clamp(s.TimeoutSec, 5, 3600);
        s.MaxMb = Math.Clamp(s.MaxMb, 1, 500);
        s.IncludePatterns = (s.IncludePatterns ?? "").Trim();
        s.ExcludePatterns = (s.ExcludePatterns ?? "").Trim();
    }

    public static LogDetail ParseLog(string? value)
    {
        switch ((value ?? "").Trim().ToLowerInvariant())
        {
            case "off": return LogDetail.Off;
            case "errors": case "error": return LogDetail.Errors;
            case "verbose": case "all": return LogDetail.Verbose;
            default: return LogDetail.Normal;
        }
    }

    public static int ParseProgress(string? value)
    {
        if (!int.TryParse((value ?? "").Trim(), out int n) || n < 0) return 1000;
        return n == 0 || n == 1 || n == 100 || n == 1000 ? n : 1000;
    }

    public static UnityMode ParseUnity(string? value)
    {
        switch ((value ?? "").Trim().ToLowerInvariant())
        {
            case "on": case "yes": case "true": case "unity": return UnityMode.On;
            case "off": case "no": case "false": case "none": return UnityMode.Off;
            default: return UnityMode.Auto;
        }
    }

    public static ThemeMode ParseTheme(string? value)
    {
        return (value ?? "").Trim().ToLowerInvariant() == "dark" ? ThemeMode.Dark : ThemeMode.Light;
    }
}
