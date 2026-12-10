// CfgClean v3 - safe deobfuscation: control-flow flattening, constant conditions,
// constant folding, value ranges, dead code, constant locals/fields, trivial proxies and
// state machines.
//
// Guarantees:
//   * Source files are NEVER modified - output goes only to --out.
//   * A file is written only if input and output parse as the selected C# version
//     (default 7.3) without errors.
//   * Risky transforms are also checked for new CS0103/CS0117/CS0128/CS0131/CS0229.
//   * After writing, every written file is re-read FROM DISK and checked again.
//   * Any doubt in a transform = skip (verdict recorded in the report).
//
// Usage:
//   CfgClean.exe                       (no arguments -> pick a file or a folder in a dialog)
//   CfgClean.exe settings              (open the settings dialog directly)
//   dotnet run -c Release -- analyze   <root> [options]
//   dotnet run -c Release -- transform <root> [options]
//   dotnet run -c Release -- validate  [root]
// Options:
//   --out <dir>            output directory (default: .\cleaned)
//   --out-file <path>      single-file mode: write the cleaned file to this exact path
//   --threads <n>          worker threads (default: CPU count, capped 16)
//   --timeout <sec>        cooperative per-file parse timeout (default 40)
//   --max-mb <n>           skip files larger than n MB (default 20)
//   --copy-unchanged       copy untouched files to the output too
//   --fast                 only unwrap while(true)/switch (fastest)
//   --no-proxy             disable trivial-proxy inlining (on by default)
//   --no-const-locals      disable constant-local substitution
//   --no-semantic-check    skip the differential semantic (CS0103/CS0131) guard
//   --no-dead-code         keep code after return/throw/break/continue
//   --no-state-machine     keep while(true)/switch loops untouched
//   --no-const-fold        disable constant/boolean expression folding
//   --no-cleanup           disable this./else/goto/empty-block cleanup
//   --no-range-fold        disable value-range branch folding
//   --theme light|dark     window theme for this run (picker/settings)
//   --csharp <version>     C# language version (6, 7, 7.1, 7.2, 7.3, 8, 9, 10,
//                          11, 12, 13, 14, latest, preview; default: 7.3)
//   --help / --version     print usage / version and exit
//   --preserve-formatting  keep input formatting (no whole-file normalization)
//   --unity auto|on|off    Unity detection profile (default: auto; the picker asks)
//   --include <globs>      only process matching .cs paths (comma separated)
//   --exclude <globs>      skip matching .cs paths (comma separated)
//   --opportunities        report what would change; never writes
//   --diff                 write a unified diff of every changed file
//   --no-json              do not write _cfgclean_report.json
//   --no-verify-idempotent skip the "second pass changes nothing" check
//   --compact              remove blank lines (string/comment contents are preserved)
//   --lang <auto|en|uk|de|pl>  interface language for this run
//   --log <off|errors|normal|verbose>  log detail for this run
//   --progress <1|100|1000|0>  console progress interval (0 = only at the end)
//   --no-console           hide the console window (interactive mode)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal readonly struct FileEntry
{
    public readonly string Path;
    public readonly long Length;
    public FileEntry(string path, long length) { Path = path; Length = length; }
}

internal sealed class Options
{
    public string Mode = "";
    public string Root = "";
    public string OutDir = "cleaned";
    public string? OutFile;
    public int Threads = Math.Clamp(Environment.ProcessorCount, 1, 16);
    public int SoftTimeoutSec = 40;
    public int MaxFileMb = 20;
    public bool CopyUnchanged;
    public bool Fast;
    public bool Proxy = true;
    public bool NoConstLocals;
    public bool NoSemanticCheck;
    public bool Opportunities;
    public bool Diff;
    public bool Json = true;
    public bool VerifyIdempotent = true;
    public bool Compact;
    // Keep the input's original formatting (no whole-file NormalizeWhitespace).
    public bool PreserveFormatting;
    public bool DeadCode = true;
    public bool? DeadCodeOverride;
    public bool MergeDeclarations;
    public bool SemanticDeep;
    public bool HotPathCache;
    public bool HoistInvariants;
    public bool ForeachToFor;
    public bool ReduceAllocations;
    public bool ConstCondition;
    public bool ConstSwitch;
    public bool IdentityFold;
    public bool BoolFold;
    public bool ConstFields;
    public bool EmptyRemoval;
    public bool ThisRemoval;
    public bool ElseFlatten;
    public bool TrailingJumps;
    public bool GotoCleanup;
    public bool UnwrapLoops;
    public int ParseTimeoutSec;
    public int PassesTimeoutSec;
    public int RenderTimeoutSec;
    public int SemanticTimeoutSec;
    public int DeepTimeoutSec;
    public int IdempotentTimeoutSec;
    public int ValidateTimeoutSec;
    public string CSharpDocumentationMode = "none";
    public string CSharpPreprocessorSymbols = "";
    public string ProtectedMembers = "";
    public string ProtectedTypes = "";
    // Per-run profile only (interactive Y/N question or --unity); never persisted.
    public UnityMode Unity = UnityMode.Auto;
    public bool UnitySpecialDeadCode;
    public bool IsUnity;
    public string UnitySource = "auto";
    public int UnityMetaWith;
    public int UnityMetaTotal;
    public string UnityPreset = "safe";
    public bool UnityPresetApplied;
    public bool StripDebugLog;
    public bool RemoveEmptyUnityCallbacks;
    public bool UnitySafeDeep;
    public bool UnityProtectYaml = true;
    public bool StripEditor;
    public bool UnityIl2Cpp;
    public bool StateMachine;
    public bool ConstFolding;
    public bool Readability;
    public bool RangeFolding;
    public string CSharpVersion = CSharpLanguage.Default;
    public string IncludePatterns = "";
    public string ExcludePatterns = "";
    public UiLanguage Language;
    public LogDetail Log;
    public int Progress;
    public bool Apply => Mode == "transform";

    /// <summary>
    /// The single place that copies persisted settings into run options.
    /// CLI invocations pass a fresh <c>new Settings()</c> (documented
    /// defaults), the interactive picker passes <c>Settings.Current</c>.
    /// </summary>
    public static Options FromSettings(Settings s, int autoThreads)
    {
        return new Options
        {
            Threads = s.Threads <= 0 ? autoThreads : Math.Clamp(s.Threads, 1, 64),
            SoftTimeoutSec = Math.Clamp(s.TimeoutSec, 5, 3600),
            MaxFileMb = Math.Clamp(s.MaxMb, 1, 500),
            CopyUnchanged = s.CopyUnchanged,
            Fast = s.Fast,
            Proxy = s.Proxy,
            NoConstLocals = !s.ConstLocals,
            DeadCode = s.DeadCode,
            MergeDeclarations = s.MergeDeclarations,
            SemanticDeep = s.SemanticDeep,
            HotPathCache = s.HotPathCache,
            HoistInvariants = s.HoistInvariants,
            ForeachToFor = s.ForeachToFor,
            ReduceAllocations = s.ReduceAllocations,
            NoSemanticCheck = !s.SemanticCheck,
            ConstCondition = s.ConstCondition,
            ConstSwitch = s.ConstSwitch,
            IdentityFold = s.IdentityFold,
            BoolFold = s.BoolFold,
            ConstFields = s.ConstFields,
            EmptyRemoval = s.EmptyRemoval,
            ThisRemoval = s.ThisRemoval,
            ElseFlatten = s.ElseFlatten,
            TrailingJumps = s.TrailingJumps,
            GotoCleanup = s.GotoCleanup,
            UnwrapLoops = s.UnwrapLoops,
            ParseTimeoutSec = s.ParseTimeoutSec,
            PassesTimeoutSec = s.PassesTimeoutSec,
            RenderTimeoutSec = s.RenderTimeoutSec,
            SemanticTimeoutSec = s.SemanticTimeoutSec,
            DeepTimeoutSec = s.DeepTimeoutSec,
            IdempotentTimeoutSec = s.IdempotentTimeoutSec,
            ValidateTimeoutSec = s.ValidateTimeoutSec,
            CSharpDocumentationMode = s.CSharpDocumentationMode,
            CSharpPreprocessorSymbols = s.CSharpPreprocessorSymbols,
            ProtectedMembers = s.ProtectedMembers,
            ProtectedTypes = s.ProtectedTypes,
            UnityPreset = s.UnityPreset,
            StripDebugLog = s.StripDebugLog,
            RemoveEmptyUnityCallbacks = s.RemoveEmptyUnityCallbacks,
            UnitySafeDeep = s.UnitySafeDeep,
            UnityProtectYaml = s.UnityProtectYaml,
            StripEditor = s.StripEditor,
            UnityIl2Cpp = s.UnityIl2Cpp,
            StateMachine = s.StateMachine,
            ConstFolding = s.ConstFolding,
            Readability = s.Readability,
            RangeFolding = s.RangeFolding,
            Json = s.JsonReport,
            VerifyIdempotent = s.VerifyIdempotent,
            Diff = s.Diff,
            Compact = s.Compact,
            PreserveFormatting = s.PreserveFormatting,
            CSharpVersion = CSharpLanguage.Normalize(s.CSharpVersion),
            IncludePatterns = s.IncludePatterns,
            ExcludePatterns = s.ExcludePatterns,
            Language = s.Language,
            Log = s.Log,
            Progress = s.Progress,
        };
    }

    /// <summary>
    /// Applies a Unity preset bundle (safe|deep|release|preserve|hotpaths).
    /// Returns false for an unknown presetname. Explicit CLI flags parsed
    /// after --unity-preset still win because this runs at parse time.
    /// </summary>
    public bool TryApplyUnityPreset(string? preset)
    {
        string p = (preset ?? "safe").Trim().ToLowerInvariant();
        switch (p)
        {
            case "safe":
                UnityPreset = p;
                return true;
            case "deep":
                SemanticDeep = true;
                break;
            case "hotpaths":
                SemanticDeep = true;
                HotPathCache = true;
                HoistInvariants = true;
                break;
            case "release":
                SemanticDeep = true;
                StripDebugLog = true;
                RemoveEmptyUnityCallbacks = true;
                break;
            case "preserve":
                PreserveFormatting = true;
                CopyUnchanged = true;
                break;
            default:
                return false;
        }
        UnityPreset = p;
        UnityPresetApplied = true;
        return true;
    }

    /// <summary>Maps run options onto the syntactic engine options (Core).</summary>
    public TransformOptions ToTransformOptions(string eol, Action<Verdict, SyntaxNode>? onVerdict, System.Threading.CancellationToken ct)
    {
        return new TransformOptions
        {
            Advanced = !Fast,
            Fast = Fast,
            Proxy = Proxy,
            ConstLocals = !NoConstLocals,
            DeadCode = DeadCode,
            StateMachine = StateMachine,
            ConstFolding = ConstFolding,
            Cleanup = Readability,
            RangeFolding = RangeFolding,
            UnitySpecialDeadCode = UnitySpecialDeadCode,
            MergeDeclarations = MergeDeclarations,
            ConstCondition = ConstCondition,
            ConstSwitch = ConstSwitch,
            IdentityFold = IdentityFold,
            BoolFold = BoolFold,
            ConstFields = ConstFields,
            EmptyRemoval = EmptyRemoval,
            ThisRemoval = ThisRemoval,
            ElseFlatten = ElseFlatten,
            TrailingJumps = TrailingJumps,
            GotoCleanup = GotoCleanup,
            UnwrapLoops = UnwrapLoops,
            StripDebugLog = StripDebugLog,
            RemoveEmptyUnityCallbacks = RemoveEmptyUnityCallbacks,
            MaxTransformsPerFile = Program.MaxTransformsPerFile,
            Eol = eol,
            CancellationToken = ct,
            OnVerdict = onVerdict,
        };
    }

    /// <summary>Maps run options onto the semantic-deep options (Core).</summary>
    public SemanticDeep.Options ToSemanticDeepOptions(
        HashSet<string> protectedMembers, HashSet<string> protectedTypes,
        Action<Verdict, SyntaxNode>? onVerdict, System.Threading.CancellationToken ct)
    {
        // Merge YAML-collected Unity asset references (UnityEvents, animation
        // events) into the protected set when the run collected them.
        if (Program.YamlProtectedNames.Count > 0)
        {
            protectedMembers = new HashSet<string>(protectedMembers, StringComparer.Ordinal);
            protectedMembers.UnionWith(Program.YamlProtectedNames);
        }
        return new SemanticDeep.Options
        {
            UnityMode = IsUnity,
            UnitySafeDeep = UnitySafeDeep,
            ProtectedMembers = protectedMembers,
            ProtectedTypes = protectedTypes,
            HotPathCache = HotPathCache,
            HoistInvariants = HoistInvariants,
            ForeachToFor = ForeachToFor,
            ReduceAllocations = ReduceAllocations,
            CancellationToken = ct,
            OnVerdict = onVerdict,
        };
    }
}

internal sealed class FileStat
{
    public readonly string Path;
    public readonly long In;
    public readonly long Out;
    public readonly int Transforms;
    public FileStat(string path, long inBytes, long outBytes, int transforms)
    {
        Path = path; In = inBytes; Out = outBytes; Transforms = transforms;
    }
}

internal static partial class Program
{
    public const int MaxTransformsPerFile = 500000;

    // Decompiled C# 7.3 is the conservative default; --csharp (or the settings
    // dialog) selects another language version. Set once before any file is parsed.
    private static CSharpParseOptions Opts = new CSharpParseOptions(
        CSharpLanguage.ToLanguageVersion(CSharpLanguage.Default),
        DocumentationMode.None, SourceCodeKind.Regular);

    private static void ApplyCSharpVersion(string version, string docMode, string symbols)
    {
        var symbolList = (symbols ?? "").Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        Opts = new CSharpParseOptions(
            CSharpLanguage.ToLanguageVersion(version),
            CSharpLanguage.ToDocumentationMode(docMode), SourceCodeKind.Regular,
            preprocessorSymbols: symbolList);
    }

    private const int WorkerStack = 32 * 1024 * 1024;

    private static readonly int VerdictCount = Enum.GetValues<Verdict>().Length;

    // Shared separator set for comma/semicolon lists (settings, globs, symbols).
    private static readonly char[] PatternSeparators = { ',', ';' };
    private static readonly long[] Totals = new long[VerdictCount];
    private static long _scanned, _prefiltered, _parsedFiles, _changedFiles, _written, _copied,
                        _badInput, _badOutput, _timeouts, _hung, _errors, _tooBig, _aborts, _skippedGenerated,
                        _bytesIn, _bytesOut, _idemChecked, _idemBad, _inaccessible;

    private static readonly ConcurrentQueue<string> LogLines = new ConcurrentQueue<string>();
    private static readonly ConcurrentDictionary<Verdict, ConcurrentQueue<string>> Examples =
        new ConcurrentDictionary<Verdict, ConcurrentQueue<string>>();
    private static readonly ConcurrentQueue<string> WrittenFiles = new ConcurrentQueue<string>();
    private static readonly ConcurrentBag<FileStat> ChangedStats = new ConcurrentBag<FileStat>();
    private static readonly ConcurrentQueue<string> DiffChunks = new ConcurrentQueue<string>();

    // Identifiers found in Unity YAML assets (.unity/.prefab/.asset/...),
    // collected once per run; merged into semantic-deep protected members.
    internal static readonly HashSet<string> YamlProtectedNames =
        new HashSet<string>(StringComparer.Ordinal);
    private static readonly CancellationTokenSource Shutdown = new CancellationTokenSource();

    // Files whose worker was abandoned by the watchdog after a hard timeout:
    // the abandoned thread must not write its result over the watchdog's copy.
    private static readonly ConcurrentDictionary<string, byte> AbandonedFiles =
        new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

    // True only for runs started from the interactive picker, which relies on
    // the persisted dialog settings. Real CLI invocations start from the
    // built-in defaults so a GUI profile cannot silently change scripted runs.
    private static bool _interactiveRun;

    private static string _rootDir = "";
    private static string _outDir = "";
    private static string? _outFile;

    // Semantic version of the tool; mirrored by <Version> in CfgClean.csproj.
    internal const string ToolVersion = "3.0.0";

    [STAThread]
    private static int Main(string[] args)
    {
        // --help / --version must work without touching settings or files.
        foreach (string a in args)
        {
            if (a == "--") break;
            if (a == "--help" || a == "-h" || a.Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(BuildUsage());
                return 0;
            }
        }
        if (args.Length > 0 && (args[0] == "--version" || args[0] == "-v" ||
            args[0].Equals("version", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("CfgClean " + ToolVersion);
            return 0;
        }

        Console.OutputEncoding = Encoding.UTF8;
        Settings.Load();
        foreach (string issue in L.LoadIssues)
            Console.Error.WriteLine("[LANG] " + issue);

        // --theme is a window preference, so apply it before the first form is created.
        for (int i = 1; i < args.Length; i++)
            if (args[i] == "--theme" && i + 1 < args.Length)
                Settings.Current.Theme = Settings.ParseTheme(args[++i]);

        Console.CancelKeyPress += (_, e) =>
        {
            if (Shutdown.IsCancellationRequested) return;
            e.Cancel = true;
            Shutdown.Cancel();
            try { Console.WriteLine(); Console.WriteLine(L.E("console.cancel")); } catch { }
        };

        if (args.Length > 0 && args[0].Equals("settings", StringComparison.OrdinalIgnoreCase))
        {
            try { Application.EnableVisualStyles(); } catch { }
            SettingsDialog.Show(null);
            return 0;
        }

        if (args.Length == 0 || IsInteractive(args[0]))
            return RunInteractive();
        return Run(args);
    }

    private static int Run(string[] args)
    {
        var o = ParseArgs(args, out string? parseError);
        if (o == null)
        {
            if (!string.IsNullOrEmpty(parseError))
                Console.Error.WriteLine("error: " + parseError);
            Console.Error.WriteLine(BuildUsage());
            return 1;
        }

        string root = Path.GetFullPath(o.Root);
        if (!File.Exists(root) && !Directory.Exists(root))
        { Console.Error.WriteLine("Not found: " + root); return 1; }

        Settings.Current.Language = o.Language;
        Settings.Current.Log = o.Log;
        Settings.Current.Progress = o.Progress;
        Settings.Current.ApplyLanguage();
        ApplyCSharpVersion(o.CSharpVersion, o.CSharpDocumentationMode, o.CSharpPreprocessorSymbols);

        if (o.OutFile != null)
        {
            string outFile = Path.GetFullPath(o.OutFile);
            if (!File.Exists(root))
            { Console.Error.WriteLine("--out-file requires a single input file, not a directory."); return 1; }
            if (string.Equals(root, outFile, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ResolveLinks(root), ResolveLinks(outFile), StringComparison.OrdinalIgnoreCase))
            { Console.Error.WriteLine("out-file == input: refusing to overwrite the source file."); return 1; }
            _outFile = outFile;
            o.OutDir = Path.GetDirectoryName(outFile) ?? Path.GetDirectoryName(root) ?? ".";
        }

        string outDir = Path.GetFullPath(o.OutDir);
        _rootDir = File.Exists(root) ? (Path.GetDirectoryName(root) ?? root) : root;
        _outDir = outDir;

        // The picker asks "Is this a Unity project?" once; the CLI defaults to auto-detection.
        // A Unity tree uses the conservative profile below (dead code is off by default).
        if (o.Mode != "validate")
        {
            var unity = UnityDetector.Detect(root, o.Unity,
                o.Apply && o.OutFile == null ? outDir : null);
            o.IsUnity = unity.IsUnity;
            o.UnitySource = unity.Source;
            o.UnityMetaWith = unity.WithMeta;
            o.UnityMetaTotal = unity.Total;
            if (o.DeadCodeOverride == true)
            {
                o.DeadCode = true;
                o.UnitySpecialDeadCode = false; // explicit --dead-code: normal pass
            }
            else if (o.DeadCodeOverride == false)
            {
                o.DeadCode = false;
                o.UnitySpecialDeadCode = false;
            }
            else if (o.IsUnity)
            {
                // Unity special dead code: unreachable-statement removal only, with
                // declarations/labels preserved (see CfgRewriter.RemoveDeadCode).
                o.UnitySpecialDeadCode = Settings.Current.UnityRemoveDeadCode;
                o.DeadCode = Settings.Current.DeadCode && o.UnitySpecialDeadCode;
            }
            else
            {
                o.DeadCode = Settings.Current.DeadCode;
                o.UnitySpecialDeadCode = false;
            }
        }

        // A preset chosen in Settings (picker runs) applies here; a CLI
        // --unity-preset already applied itself at parse time.
        if (o.Mode != "validate" && o.IsUnity && !o.UnityPresetApplied)
            o.TryApplyUnityPreset(o.UnityPreset);

        // YAML asset references (UnityEvents/animation events) protect member
        // names from semantic-deep removal in Unity projects.
        if (o.Mode != "validate" && o.IsUnity && o.SemanticDeep && o.UnityProtectYaml && Directory.Exists(root))
        {
            int yamlFiles = CollectYamlProtectedNames(root, o.Apply && o.OutFile == null ? outDir : null);
            if (yamlFiles > 0)
                Console.WriteLine($"unity yaml protection: {YamlProtectedNames.Count} names from {yamlFiles} asset files");
        }

        if (o.Apply)
        {
            if (o.OutFile == null)
            {
                // Refuse when the output directory is the source root or one
                // of its ancestors (writing there would land on the sources,
                // and collection would exclude everything anyway). An output
                // directory *inside* the root is fine: it is excluded from
                // collection. ResolveLinks defeats symlink aliases.
                string rootCmp = ResolveLinks(_rootDir).TrimEnd('\\', '/');
                string outCmp = ResolveLinks(outDir).TrimEnd('\\', '/');
                if (string.Equals(rootCmp, outCmp, StringComparison.OrdinalIgnoreCase) ||
                    rootCmp.StartsWith(outCmp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                { Console.Error.WriteLine("out directory contains the source root: refusing to write over the source files."); return 1; }
            }
            Directory.CreateDirectory(outDir);
            if (o.OutFile == null &&
                Directory.EnumerateFileSystemEntries(outDir).Any(x => !IsSelfArtifactName(Path.GetFileName(x))))
                Console.WriteLine(string.Format(L.E("warn.notEmpty"), outDir));
        }

        var sw = Stopwatch.StartNew();
        var files = Collect(root, o.Mode == "validate" ? null : (o.Apply ? outDir : null), o);
        // Largest first: worker threads finish big files early instead of tail-straggling at the end.
        files.Sort((a, b) => b.Length.CompareTo(a.Length));
        string unityInfo = o.Mode == "validate"
            ? ""
            : $" unity={(o.IsUnity ? "on" : "off")} source={o.UnitySource} deadCode={(o.DeadCode ? "on" : "off")}";
        if (o.UnityMetaTotal > 0)
            unityInfo += $" meta={o.UnityMetaWith}/{o.UnityMetaTotal}";
        if (o.IsUnity && o.UnityPreset != "safe")
            unityInfo += $" preset={o.UnityPreset}";
        Console.WriteLine($"mode={o.Mode} files={files.Count} threads={o.Threads} csharp={o.CSharpVersion} fast={o.Fast}" +
                          (o.Opportunities ? " opportunities=true" : "") + unityInfo);
        if (o.Mode != "validate")
            Console.WriteLine("out=" + (o.Apply ? (o.OutFile ?? outDir) : "(analyze - nothing will be written)"));
        if (o.IsUnity && o.Apply && !o.CopyUnchanged && o.OutFile == null)
            Console.WriteLine(L.E("unity.mirrorHint"));

        int exit = 0;
        if (o.Mode == "validate")
        {
            int bad = ValidateFiles(files, o, L.E("progress.validate"), false);
            Console.WriteLine($"validate: files={files.Count} invalid={bad}");
            exit = bad == 0 ? 0 : 2;
        }
        else
        {
            int hardTimeoutSec = EffectiveStageSec(o.ParseTimeoutSec, o.SoftTimeoutSec)
                + EffectiveStageSec(o.PassesTimeoutSec, o.SoftTimeoutSec)
                + EffectiveStageSec(o.RenderTimeoutSec, o.SoftTimeoutSec)
                + EffectiveStageSec(o.SemanticTimeoutSec, o.SoftTimeoutSec)
                + EffectiveStageSec(o.DeepTimeoutSec, o.SoftTimeoutSec)
                + EffectiveStageSec(o.IdempotentTimeoutSec, o.SoftTimeoutSec) + 30;
            RunParallel(files, o.Threads, hardTimeoutSec,
                fe => ProcessFile(fe, o, outDir),
                fe =>
                {
                    Interlocked.Increment(ref _hung);
                    Log(LogLevel.Error, "[HUNG] " + fe.Path);
                    // Skip+copy for hung files: the abandoned worker still runs in the
                    // background, but the run must produce a complete mirror now.
                    if (o.Apply && o.CopyUnchanged)
                    {
                        try
                        {
                            string dest = DestPath(fe.Path, outDir);
                            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                            File.Copy(fe.Path, dest, true);
                            Interlocked.Increment(ref _copied);
                        }
                        catch (Exception ex)
                        {
                            Log(LogLevel.Error, "[COPY FAIL] " + fe.Path + " :: " + ex.Message);
                        }
                    }
                },
                L.E("progress.files"), true);

            bool cancelled = Shutdown.IsCancellationRequested;
            if (cancelled) exit = 130;

            // --copy-unchanged should produce a complete, usable mirror: bring over every
            // non-.cs asset (asmdef, json, shaders, textures, ...) untouched.
            if (!cancelled && o.Apply && o.CopyUnchanged && Directory.Exists(root))
                MirrorNonCodeFiles(root, outDir, o.IsUnity);

            PrintStats(o);

            if (!cancelled && o.Apply)
            {
                var written = new List<FileEntry>();
                foreach (var p in WrittenFiles) written.Add(new FileEntry(p, 0));
                Console.WriteLine("\n" + string.Format(L.E("console.finalCheck"), written.Count));
                int bad = ValidateFiles(written, o, L.E("progress.validate"), true);
                Console.WriteLine(string.Format(L.E("console.finalResult"), bad));
                if (bad > 0 || Interlocked.Read(ref _badOutput) > 0 || Interlocked.Read(ref _aborts) > 0) exit = 2;
            }
        }

        // Any file-level failure (bad input/output, processing error, timeout,
        // hung worker, non-idempotent result) makes the run fail for scripts.
        if (exit == 0 &&
            (Interlocked.Read(ref _badInput) > 0 || Interlocked.Read(ref _badOutput) > 0 ||
             Interlocked.Read(ref _errors) > 0 || Interlocked.Read(ref _aborts) > 0 ||
             Interlocked.Read(ref _timeouts) > 0 || Interlocked.Read(ref _hung) > 0 ||
             Interlocked.Read(ref _idemBad) > 0))
            exit = 2;

        string report = o.Apply
            ? Path.Combine(outDir, "_cfgclean_report.txt")
            : Path.Combine(Path.GetTempPath(), "cfgclean_report.txt");
        string reportDir = Path.GetDirectoryName(Path.GetFullPath(report)) ?? ".";
        WriteReport(report, o);
        if (o.Json)
            WriteJsonReport(Path.Combine(reportDir, o.Apply ? "_cfgclean_report.json" : "cfgclean_report.json"), o, sw);
        if (o.Diff)
        {
            string diffPath = Path.Combine(reportDir, o.Apply ? "_cfgclean_diff.txt" : "cfgclean_diff.txt");
            try
            {
                var sb = new StringBuilder();
                foreach (var chunk in DiffChunks) sb.Append(chunk);
                File.WriteAllText(diffPath, sb.ToString(), new UTF8Encoding(true));
                Console.WriteLine(string.Format(L.E("console.diff"), Path.GetFullPath(diffPath)));
            }
            catch (Exception ex) { Console.Error.WriteLine("Could not write diff: " + ex.Message); }
        }
        Console.WriteLine("\n" + string.Format(L.E("console.report"), Path.GetFullPath(report), sw.Elapsed.ToString(@"hh\:mm\:ss")));
        return exit;
    }
}
