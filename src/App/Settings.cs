// CfgClean v3 - persistent user settings (language, C# version, log, progress, console and cleaning defaults).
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

// UnityMode lives in Core (CfgClean.Core.UnityMode.cs) so that the Unity
// detector can live in the engine library too.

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

    // Optional per-file stage lines in the console (parse/passes/render/semantic/write).
    public bool ShowStage { get; set; }

    // C# language version used for parsing and validation. The default keeps
    // decompiled C# 7.3 sources working exactly as before; newer versions can be
    // selected explicitly for modern source.
    public string CSharpVersion { get; set; } = CSharpLanguage.Default;

    // Defaults for the transform mode. CLI flags override them for a single run.
    // Fast is the speed switch: it only performs loop unflattening/state machines.
    public bool Fast { get; set; }

    // Individual function groups (all on by default).
    public bool StateMachine { get; set; } = true;
    public bool ConstFolding { get; set; } = true;
    public bool Readability { get; set; } = true;
    public bool RangeFolding { get; set; } = true;

    public bool Proxy { get; set; } = true;
    public bool ConstLocals { get; set; } = true;
    public bool DeadCode { get; set; } = true;
    // Merge consecutive same-type local declarations into one (max 7 declarators).
    public bool MergeDeclarations { get; set; }

    // Semantic deep clean: bind the file with a Roslyn SemanticModel and remove
    // redundant casts, replace cross-type const references by their values, and
    // remove unused private members. RAM-heavy, hence off by default.
    public bool SemanticDeep { get; set; }

    // Granular sub-toggles under the ConstFolding/Readability masters (all on by default).
    public bool ConstCondition { get; set; } = true;
    public bool ConstSwitch { get; set; } = true;
    public bool IdentityFold { get; set; } = true;
    public bool BoolFold { get; set; } = true;
    public bool ConstFields { get; set; } = true;
    public bool EmptyRemoval { get; set; } = true;
    public bool ThisRemoval { get; set; } = true;
    public bool ElseFlatten { get; set; } = true;
    public bool TrailingJumps { get; set; } = true;
    public bool GotoCleanup { get; set; } = true;
    public bool UnwrapLoops { get; set; } = true;

    // Per-stage timeouts in seconds; 0 = use the global TimeoutSec for that stage.
    public int ParseTimeoutSec { get; set; }
    public int PassesTimeoutSec { get; set; }
    public int RenderTimeoutSec { get; set; }
    public int SemanticTimeoutSec { get; set; }
    public int DeepTimeoutSec { get; set; }
    public int IdempotentTimeoutSec { get; set; }
    public int ValidateTimeoutSec { get; set; }

    // Detailed C# parse configuration.
    public string CSharpDocumentationMode { get; set; } = "none";
    public string CSharpPreprocessorSymbols { get; set; } = "";

    // Semantic-deep exclusions: member/type names never removed (comma/semicolon list).
    public string ProtectedMembers { get; set; } = "";
    public string ProtectedTypes { get; set; } = "";

    // Differential semantic guard (reject output introducing new guarded errors).
    public bool SemanticCheck { get; set; } = true;

    // Runtime optimizations of the cleaned code (need semantic-deep; off by default).
    public bool HotPathCache { get; set; }
    public bool HoistInvariants { get; set; }
    public bool ForeachToFor { get; set; }
    public bool ReduceAllocations { get; set; }
    public bool VerifyIdempotent { get; set; } = true;
    public bool JsonReport { get; set; } = true;
    public bool Diff { get; set; }
    public bool Compact { get; set; }
    // Keep the input's formatting instead of normalizing the whole output file.
    public bool PreserveFormatting { get; set; }
    public bool CopyUnchanged { get; set; }

    // 0 = use the CPU count (capped at 16).
    public int Threads { get; set; }
    public int TimeoutSec { get; set; } = 40;
    public int MaxMb { get; set; } = 20;

    // Optional glob filters for .cs files, comma or semicolon separated.
    public string IncludePatterns { get; set; } = "";
    public string ExcludePatterns { get; set; } = "";

    // Unity special dead code: only unreachable statements after a terminator are removed,
    // and declarations/labels after a terminator are preserved. On by default for Unity;
    // uncheck to turn the special pass off for Unity projects.
    public bool UnityRemoveDeadCode { get; set; } = true;

    // Unity preset applied when a run is detected as a Unity project
    // (safe|deep|release|preserve|hotpaths). CLI --unity-preset overrides it.
    public string UnityPreset { get; set; } = "safe";

    // Remove Debug.Log* call statements with pure arguments.
    public bool StripDebugLog { get; set; }

    // Remove empty Unity lifecycle callbacks (Awake/Update/...) on MonoBehaviour types.
    public bool RemoveEmptyUnityCallbacks { get; set; }

    // In Unity mode, allow semantic-deep to remove unused private members under
    // the usual protections (lifecycle names, attributes, YAML/string references).
    public bool UnitySafeDeep { get; set; }

    // Scan .unity/.prefab/.asset/... YAML for identifiers and protect those
    // member names from semantic-deep removal (UnityEvents, animation events).
    public bool UnityProtectYaml { get; set; } = true;

    // Strip UnityEditor-only code (#if UNITY_EDITOR regions, UnityEditor usings).
    public bool StripEditor { get; set; }

    // Skip IL2CPP/DummyDll stub files (nearly all method bodies empty).
    public bool UnityIl2Cpp { get; set; }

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
        catch (Exception ex)
        {
            Current = new Settings();
            try { Console.Error.WriteLine("[SETTINGS] could not load " + FilePath + ": " + ex.Message + " (built-in defaults used)"); } catch { }
        }

        Normalize(Current);
        L.Set(Current.Language);
        return Current;
    }

    // Returns true when the settings were written; failures are reported on
    // stderr instead of being silently swallowed (the user must not believe
    // settings were saved when they were not).
    public bool Save()
    {
        Normalize(this);
        try
        {
            Directory.CreateDirectory(FolderPath);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
            return true;
        }
        catch (Exception ex)
        {
            // Settings are a convenience; a read-only profile must not break cleaning.
            try { Console.Error.WriteLine("[SETTINGS] could not save " + FilePath + ": " + ex.Message); } catch { }
            return false;
        }
    }

    public void ApplyLanguage() => L.Set(Language);

    public static void Normalize(Settings s)
    {
        if (!Enum.IsDefined<UiLanguage>(s.Language)) s.Language = UiLanguage.Auto;
        if (!Enum.IsDefined<LogDetail>(s.Log)) s.Log = LogDetail.Normal;
        if (!Enum.IsDefined<ThemeMode>(s.Theme)) s.Theme = ThemeMode.Light;
        s.CSharpVersion = CSharpLanguage.Normalize(s.CSharpVersion);
        s.CSharpDocumentationMode = CSharpLanguage.NormalizeDocumentationMode(s.CSharpDocumentationMode);
        s.CSharpPreprocessorSymbols = (s.CSharpPreprocessorSymbols ?? "").Trim();
        s.ProtectedMembers = (s.ProtectedMembers ?? "").Trim();
        s.ProtectedTypes = (s.ProtectedTypes ?? "").Trim();
        s.ParseTimeoutSec = Math.Clamp(s.ParseTimeoutSec, 0, 3600);
        s.PassesTimeoutSec = Math.Clamp(s.PassesTimeoutSec, 0, 3600);
        s.RenderTimeoutSec = Math.Clamp(s.RenderTimeoutSec, 0, 3600);
        s.SemanticTimeoutSec = Math.Clamp(s.SemanticTimeoutSec, 0, 3600);
        s.DeepTimeoutSec = Math.Clamp(s.DeepTimeoutSec, 0, 3600);
        s.IdempotentTimeoutSec = Math.Clamp(s.IdempotentTimeoutSec, 0, 3600);
        s.ValidateTimeoutSec = Math.Clamp(s.ValidateTimeoutSec, 0, 3600);
        if (s.Progress != 0 && s.Progress != 1 && s.Progress != 100 && s.Progress != 1000)
            s.Progress = 1000;

        s.Threads = Math.Clamp(s.Threads, 0, 64);
        s.TimeoutSec = Math.Clamp(s.TimeoutSec, 5, 3600);
        s.MaxMb = Math.Clamp(s.MaxMb, 1, 500);
        s.IncludePatterns = (s.IncludePatterns ?? "").Trim();
        s.ExcludePatterns = (s.ExcludePatterns ?? "").Trim();
        string preset = (s.UnityPreset ?? "safe").Trim().ToLowerInvariant();
        s.UnityPreset = preset == "deep" || preset == "release" || preset == "preserve" || preset == "hotpaths"
            ? preset : "safe";
    }

    /// <summary>Canonical Unity preset names (also used by --unity-preset).</summary>
    public static readonly string[] UnityPresets = { "safe", "deep", "release", "preserve", "hotpaths" };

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
        return string.Equals((value ?? "").Trim(), "dark", StringComparison.OrdinalIgnoreCase)
            ? ThemeMode.Dark : ThemeMode.Light;
    }
}
