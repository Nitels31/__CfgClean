// CfgClean v3 - safe deobfuscation: control-flow flattening, constant conditions,
// constant folding, value ranges, dead code, constant locals/fields, trivial proxies and
// state machines.
//
// Guarantees:
//   * Source files are NEVER modified - output goes only to --out.
//   * A file is written only if input and output parse as C# 7.3 without errors.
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
//   --no-dead-code         keep code after return/throw/break/continue
//   --no-state-machine     keep while(true)/switch loops untouched
//   --no-const-fold        disable constant/boolean expression folding
//   --no-cleanup           disable this./else/goto/empty-block cleanup
//   --no-range-fold        disable value-range branch folding
//   --theme light|dark     window theme for this run (picker/settings)
//   --unity auto|on|off    Unity detection and profile (default: auto)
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
    public bool Opportunities;
    public bool Diff;
    public bool Json = true;
    public bool VerifyIdempotent = true;
    public bool Compact;
    public bool DeadCode = true;
    public bool? DeadCodeOverride;
    public bool StateMachine = Settings.Current.StateMachine;
    public bool ConstFolding = Settings.Current.ConstFolding;
    public bool Readability = Settings.Current.Readability;
    public bool RangeFolding = Settings.Current.RangeFolding;
    public UnityMode Unity = Settings.Current.Unity;
    public bool IsUnity;
    public string UnitySource = "auto";
    public int UnityMetaWith;
    public int UnityMetaTotal;
    public string IncludePatterns = Settings.Current.IncludePatterns;
    public string ExcludePatterns = Settings.Current.ExcludePatterns;
    public UiLanguage Language = Settings.Current.Language;
    public LogDetail Log = Settings.Current.Log;
    public int Progress = Settings.Current.Progress;
    public bool Apply => Mode == "transform";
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

internal static class Program
{
    public const int MaxTransformsPerFile = 500000;

    // KSP 1.12.5 = Unity 2019.4 = C# 7.3
    private static readonly CSharpParseOptions Opts = new CSharpParseOptions(
        LanguageVersion.CSharp7_3, DocumentationMode.None, SourceCodeKind.Regular);

    private const int WorkerStack = 256 * 1024 * 1024;

    private static readonly int VerdictCount = Enum.GetValues(typeof(Verdict)).Length;
    private static readonly long[] Totals = new long[VerdictCount];
    private static long _scanned, _prefiltered, _parsedFiles, _changedFiles, _written, _copied,
                        _badInput, _badOutput, _timeouts, _hung, _errors, _tooBig, _aborts, _skippedGenerated,
                        _bytesIn, _bytesOut, _idemChecked, _idemBad;

    private static readonly ConcurrentQueue<string> LogLines = new ConcurrentQueue<string>();
    private static readonly ConcurrentDictionary<Verdict, ConcurrentQueue<string>> Examples =
        new ConcurrentDictionary<Verdict, ConcurrentQueue<string>>();
    private static readonly ConcurrentQueue<string> WrittenFiles = new ConcurrentQueue<string>();
    private static readonly ConcurrentBag<FileStat> ChangedStats = new ConcurrentBag<FileStat>();
    private static readonly ConcurrentQueue<string> DiffChunks = new ConcurrentQueue<string>();
    private static readonly CancellationTokenSource Shutdown = new CancellationTokenSource();

    private static string _rootDir = "";
    private static string _outDir = "";
    private static string? _outFile;

    [STAThread]
    private static int Main(string[] args)
    {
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
            try { Console.WriteLine(); Console.WriteLine(L.T("console.cancel")); } catch { }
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
        var o = ParseArgs(args);
        if (o == null)
        {
            Console.Error.WriteLine(
                "usage: CfgClean (no arguments = picker) | settings | analyze|opportunities|transform|validate <root> [--out <dir>] [--out-file <path>]\n" +
                "       [--threads N|auto] [--timeout S] [--max-mb N] [--copy-unchanged] [--fast] [--no-proxy] [--no-const-locals]\n" +
                "       [--dead-code|--no-dead-code] [--state-machine|--no-state-machine] [--const-fold|--no-const-fold]\n" +
                "       [--cleanup|--no-cleanup] [--range-fold|--no-range-fold] [--theme light|dark]\n" +
                "       [--unity auto|on|off] [--include GLOB] [--exclude GLOB]\n" +
                "       [--opportunities] [--diff] [--no-json] [--no-verify-idempotent] [--compact]\n" +
                "       [--lang auto|en|uk|de|pl] [--log off|errors|normal|verbose] [--progress 1|100|1000|0] [--no-console]\n" +
                @"  default out: .\cleaned");
            return 1;
        }

        string root = Path.GetFullPath(o.Root);
        if (!File.Exists(root) && !Directory.Exists(root))
        { Console.Error.WriteLine("Not found: " + root); return 1; }

        Settings.Current.Language = o.Language;
        Settings.Current.Log = o.Log;
        Settings.Current.Progress = o.Progress;
        Settings.Current.ApplyLanguage();

        if (o.OutFile != null)
        {
            string outFile = Path.GetFullPath(o.OutFile);
            if (!File.Exists(root))
            { Console.Error.WriteLine("--out-file requires a single input file, not a directory."); return 1; }
            if (string.Equals(root, outFile, StringComparison.OrdinalIgnoreCase))
            { Console.Error.WriteLine("out-file == input: refusing to overwrite the source file."); return 1; }
            _outFile = outFile;
            o.OutDir = Path.GetDirectoryName(outFile) ?? Path.GetDirectoryName(root) ?? ".";
        }

        string outDir = Path.GetFullPath(o.OutDir);
        _rootDir = File.Exists(root) ? (Path.GetDirectoryName(root) ?? root) : root;
        _outDir = outDir;

        if (o.Mode != "validate")
        {
            var unity = UnityDetector.Detect(root, o.Unity,
                o.Apply && o.OutFile == null ? outDir : null);
            o.IsUnity = unity.IsUnity;
            o.UnitySource = unity.Source;
            o.UnityMetaWith = unity.WithMeta;
            o.UnityMetaTotal = unity.Total;
            o.DeadCode = o.DeadCodeOverride ?? (Settings.Current.DeadCode && !(o.IsUnity && !Settings.Current.UnityRemoveDeadCode));
        }

        if (o.Apply)
        {
            if (o.OutFile == null &&
                string.Equals(root.TrimEnd('\\', '/'), outDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            { Console.Error.WriteLine("out == root: refusing to write over the source files."); return 1; }
            Directory.CreateDirectory(outDir);
            if (o.OutFile == null &&
                Directory.EnumerateFileSystemEntries(outDir).Any(x => !IsSelfArtifactName(Path.GetFileName(x))))
                Console.WriteLine(string.Format(L.T("warn.notEmpty"), outDir));
        }

        var sw = Stopwatch.StartNew();
        var files = Collect(root, o.Mode == "validate" ? null : (o.Apply ? outDir : null), o);
        string unityInfo = o.Mode == "validate"
            ? ""
            : $" unity={(o.IsUnity ? "on" : "off")} source={o.UnitySource} deadCode={(o.DeadCode ? "on" : "off")}";
        if (o.UnityMetaTotal > 0)
            unityInfo += $" meta={o.UnityMetaWith}/{o.UnityMetaTotal}";
        Console.WriteLine($"mode={o.Mode} files={files.Count} threads={o.Threads} lang=CSharp7_3 fast={o.Fast}" +
                          (o.Opportunities ? " opportunities=true" : "") + unityInfo);
        if (o.Mode != "validate")
            Console.WriteLine("out=" + (o.Apply ? (o.OutFile ?? outDir) : "(analyze - nothing will be written)"));
        if (o.IsUnity && o.Apply && !o.CopyUnchanged && o.OutFile == null)
            Console.WriteLine(L.T("unity.mirrorHint"));

        int exit = 0;
        if (o.Mode == "validate")
        {
            int bad = ValidateFiles(files, o, L.T("progress.validate"), false);
            Console.WriteLine($"validate: files={files.Count} invalid={bad}");
            exit = bad == 0 ? 0 : 2;
        }
        else
        {
            RunParallel(files, o.Threads, o.SoftTimeoutSec * 3,
                fe => ProcessFile(fe, o, outDir),
                fe => { Interlocked.Increment(ref _hung); Log(LogLevel.Error, "[HUNG] " + fe.Path); },
                L.T("progress.files"), true);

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
                Console.WriteLine("\n" + string.Format(L.T("console.finalCheck"), written.Count));
                int bad = ValidateFiles(written, o, L.T("progress.validate"), true);
                Console.WriteLine(string.Format(L.T("console.finalResult"), bad));
                if (bad > 0 || Interlocked.Read(ref _badOutput) > 0 || Interlocked.Read(ref _aborts) > 0) exit = 2;
            }
        }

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
                Console.WriteLine(string.Format(L.T("console.diff"), Path.GetFullPath(diffPath)));
            }
            catch (Exception ex) { Console.Error.WriteLine("Could not write diff: " + ex.Message); }
        }
        Console.WriteLine("\n" + string.Format(L.T("console.report"), Path.GetFullPath(report), sw.Elapsed.ToString(@"hh\:mm\:ss")));
        return exit;
    }

    // ------------------------------------------------------------------ interactive (Windows Explorer)
    private static bool IsInteractive(string s)
        => s.Equals("gui", StringComparison.OrdinalIgnoreCase) ||
           s.Equals("pick", StringComparison.OrdinalIgnoreCase) ||
           s.Equals("interactive", StringComparison.OrdinalIgnoreCase);

    private enum TargetKind { File, Folder, Settings, Cancel }

    // No command line -> ask whether to clean one file or a whole folder, then run.
    private static int RunInteractive()
    {
        try { Application.EnableVisualStyles(); } catch { }
        ApplyConsoleVisibility();

        while (true)
        {
            var kind = AskTargetKind();
            switch (kind)
            {
                case TargetKind.Cancel:
                    Console.WriteLine(L.T("common.cancelled"));
                    return 0;
                case TargetKind.Settings:
                    SettingsDialog.Show(null);
                    ApplyConsoleVisibility();
                    continue;
                case TargetKind.File:
                    return RunInteractiveFile();
                default:
                    return RunInteractiveFolder();
            }
        }
    }

    // First dialog: an explicit choice, so it is obvious what the program expects.
    private static TargetKind AskTargetKind()
    {
        using var form = new Form
        {
            Text = L.T("pick.title"),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(460, 220),
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
        };

        var label = new Label
        {
            Text = L.T("pick.label"),
            AutoSize = false,
            Location = new Point(12, 15),
            Size = new Size(436, 40),
        };
        var fileButton = new Button
        {
            Text = L.T("pick.file"),
            Location = new Point(12, 62),
            Size = new Size(210, 40),
        };
        var folderButton = new Button
        {
            Text = L.T("pick.folder"),
            Location = new Point(234, 62),
            Size = new Size(210, 40),
        };
        var settingsButton = new Button
        {
            Text = L.T("pick.settings"),
            Location = new Point(12, 116),
            Size = new Size(210, 34),
        };
        var cancelButton = new Button
        {
            Text = L.T("pick.cancel"),
            DialogResult = DialogResult.Cancel,
            Location = new Point(234, 116),
            Size = new Size(210, 34),
        };

        fileButton.Click += (_, _) => { form.Tag = TargetKind.File; form.DialogResult = DialogResult.OK; };
        folderButton.Click += (_, _) => { form.Tag = TargetKind.Folder; form.DialogResult = DialogResult.OK; };
        settingsButton.Click += (_, _) => { form.Tag = TargetKind.Settings; form.DialogResult = DialogResult.OK; };
        form.CancelButton = cancelButton;
        form.AcceptButton = fileButton;
        form.Controls.AddRange(new Control[] { label, fileButton, folderButton, settingsButton, cancelButton });
        Theme.Apply(form);

        return form.ShowDialog() == DialogResult.OK && form.Tag is TargetKind k ? k : TargetKind.Cancel;
    }

    private static int RunInteractiveFolder()
    {
        Console.WriteLine(L.T("folder.step1"));
        string? src = PickFolder(L.T("folder.step1"), null);
        if (src == null) { Console.WriteLine(L.T("common.cancelled")); return 0; }

        Console.WriteLine(L.T("folder.step2"));
        string? dst = PickFolder(L.T("folder.step2"),
                                 Path.GetDirectoryName(Path.GetFullPath(src).TrimEnd('\\', '/')));
        if (dst == null) { Console.WriteLine(L.T("common.cancelled")); return 0; }

        if (SamePath(src, dst))
        {
            MessageBox.Show(L.T("msg.sameFolder"), "CfgClean", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        Console.WriteLine(L.T("io.sourceFolder") + src);
        Console.WriteLine(L.T("io.destFolder") + dst);
        Console.WriteLine();

        // Complete mirror of the source tree: changed files are rewritten, the rest are copied.
        int code = Run(new[] { "transform", src, "--out", dst, "--copy-unchanged" });
        ShowSummary(Path.Combine(dst, "_cfgclean_report.txt"), code);
        return code;
    }

    private static int RunInteractiveFile()
    {
        Console.WriteLine(L.T("file.step1"));
        using var open = new OpenFileDialog
        {
            Title = L.T("file.step1"),
            Filter = L.T("file.filter"),
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true,
        };
        if (open.ShowDialog() != DialogResult.OK) { Console.WriteLine(L.T("common.cancelled")); return 0; }
        string src = open.FileName;

        Console.WriteLine(L.T("file.step2"));
        using var save = new SaveFileDialog
        {
            Title = L.T("file.step2"),
            Filter = L.T("file.filter"),
            DefaultExt = "cs",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = Path.GetFileName(src),
            InitialDirectory = Path.GetDirectoryName(src),
        };
        if (save.ShowDialog() != DialogResult.OK) { Console.WriteLine(L.T("common.cancelled")); return 0; }
        string dst = save.FileName;

        if (SamePath(src, dst))
        {
            MessageBox.Show(L.T("msg.sameFile"), "CfgClean", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        Console.WriteLine(L.T("io.sourceFile") + src);
        Console.WriteLine(L.T("io.destFile") + dst);
        Console.WriteLine();

        int code = Run(new[] { "transform", src, "--out-file", dst, "--copy-unchanged" });
        ShowSummary(Path.Combine(Path.GetDirectoryName(dst) ?? "", "_cfgclean_report.txt"), code);
        return code;
    }

    private static void ShowSummary(string report, int code)
    {
        string text =
            L.T("summary.done") + "\n\n" +
            string.Format(L.T("summary.scanned"), _scanned) + "\n" +
            string.Format(L.T("summary.rewritten"), _written) + "\n" +
            string.Format(L.T("summary.size"), _bytesIn / 1024.0, _bytesOut / 1024.0) + "\n" +
            string.Format(L.T("summary.copied"), _copied) + "\n" +
            string.Format(L.T("summary.errors"), _errors + _aborts) + "\n\n" +
            string.Format(L.T("summary.report"), report);

        MessageBox.Show(text, "CfgClean", MessageBoxButtons.OK,
            code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

        if (_consoleVisible)
        {
            Console.WriteLine("\n" + L.T("summary.pressKey"));
            try { Console.ReadKey(true); } catch { }
        }
    }

    private static bool _consoleVisible = true;

    // The picker mode may hide its console; CLI mode always keeps it visible.
    private static void ApplyConsoleVisibility()
    {
        if (!OperatingSystem.IsWindows()) return;
        IntPtr handle = GetConsoleWindow();
        if (handle == IntPtr.Zero) return;
        _consoleVisible = Settings.Current.ShowConsole;
        ShowWindow(handle, _consoleVisible ? 5 : 0);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'),
                         Path.GetFullPath(b).TrimEnd('\\', '/'),
                         StringComparison.OrdinalIgnoreCase);

    private static string? PickFolder(string title, string? initial)
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = title,
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
            };
            if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                dlg.SelectedPath = initial!;
            return dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath)
                ? dlg.SelectedPath
                : null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(string.Format(L.T("io.pickerFail"), ex.Message));
            Console.Write(title + ": ");
            string? s = Console.ReadLine();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
    }

    // ------------------------------------------------------------------ arguments
    private static Options? ParseArgs(string[] args)
    {
        if (args.Length < 1) return null;
        var s = Settings.Current;
        int autoThreads = Math.Clamp(Environment.ProcessorCount, 1, 16);
        var o = new Options
        {
            Mode = args[0].ToLowerInvariant(),
            Threads = s.Threads <= 0 ? autoThreads : Math.Clamp(s.Threads, 1, 64),
            SoftTimeoutSec = Math.Clamp(s.TimeoutSec, 5, 3600),
            MaxFileMb = Math.Clamp(s.MaxMb, 1, 500),
            CopyUnchanged = s.CopyUnchanged,
            Fast = s.Fast,
            Proxy = s.Proxy,
            NoConstLocals = !s.ConstLocals,
            DeadCode = s.DeadCode,
            StateMachine = s.StateMachine,
            ConstFolding = s.ConstFolding,
            Readability = s.Readability,
            RangeFolding = s.RangeFolding,
            Json = s.JsonReport,
            VerifyIdempotent = s.VerifyIdempotent,
            Diff = s.Diff,
            Compact = s.Compact,
            Unity = s.Unity,
            IncludePatterns = s.IncludePatterns,
            ExcludePatterns = s.ExcludePatterns,
        };
        if (o.Mode == "opportunities") { o.Opportunities = true; o.Mode = "analyze"; }
        if (o.Mode != "analyze" && o.Mode != "transform" && o.Mode != "validate") return null;

        string? root = null;
        bool includeSeen = false, excludeSeen = false;
        try
        {
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--out": o.OutDir = args[++i]; break;
                    case "--out-file": o.OutFile = args[++i]; break;
                    case "--threads":
                    {
                        string value = args[++i].Trim();
                        o.Threads = value.Equals("auto", StringComparison.OrdinalIgnoreCase) || value == "0"
                            ? autoThreads
                            : Math.Clamp(int.Parse(value), 1, 64);
                        break;
                    }
                    case "--timeout": o.SoftTimeoutSec = Math.Clamp(int.Parse(args[++i]), 5, 3600); break;
                    case "--max-mb": o.MaxFileMb = Math.Clamp(int.Parse(args[++i]), 1, 500); break;
                    case "--copy-unchanged": o.CopyUnchanged = true; break;
                    case "--no-copy-unchanged": o.CopyUnchanged = false; break;
                    case "--fast": o.Fast = true; break;
                    case "--no-fast": o.Fast = false; break;
                    case "--proxy": o.Proxy = true; break;
                    case "--no-proxy": o.Proxy = false; break;
                    case "--const-locals": o.NoConstLocals = false; break;
                    case "--no-const-locals": o.NoConstLocals = true; break;
                    case "--lang": o.Language = L.Parse(args[++i]); break;
                    case "--log": o.Log = Settings.ParseLog(args[++i]); break;
                    case "--progress": o.Progress = Settings.ParseProgress(args[++i]); break;
                    case "--no-console": Settings.Current.ShowConsole = false; break;
                    case "--opportunities": o.Opportunities = true; break;
                    case "--diff": o.Diff = true; break;
                    case "--no-diff": o.Diff = false; break;
                    case "--json": o.Json = true; break;
                    case "--no-json": o.Json = false; break;
                    case "--verify-idempotent": o.VerifyIdempotent = true; break;
                    case "--no-verify-idempotent": o.VerifyIdempotent = false; break;
                    case "--compact": o.Compact = true; break;
                    case "--no-compact": o.Compact = false; break;
                    case "--dead-code": o.DeadCodeOverride = true; break;
                    case "--no-dead-code": o.DeadCodeOverride = false; break;
                    case "--state-machine": o.StateMachine = true; break;
                    case "--no-state-machine": o.StateMachine = false; break;
                    case "--const-fold": o.ConstFolding = true; break;
                    case "--no-const-fold": o.ConstFolding = false; break;
                    case "--cleanup": o.Readability = true; break;
                    case "--no-cleanup": o.Readability = false; break;
                    case "--range-fold": o.RangeFolding = true; break;
                    case "--no-range-fold": o.RangeFolding = false; break;
                    case "--theme": Settings.Current.Theme = Settings.ParseTheme(args[++i]); break;
                    case "--unity": o.Unity = Settings.ParseUnity(args[++i]); break;
                    case "--unity-auto": o.Unity = UnityMode.Auto; break;
                    case "--no-unity": o.Unity = UnityMode.Off; break;
                    case "--include":
                    {
                        string value = args[++i];
                        o.IncludePatterns = includeSeen ? CombinePatterns(o.IncludePatterns, value) : value;
                        includeSeen = true;
                        break;
                    }
                    case "--exclude":
                    {
                        string value = args[++i];
                        o.ExcludePatterns = excludeSeen ? CombinePatterns(o.ExcludePatterns, value) : value;
                        excludeSeen = true;
                        break;
                    }
                    default:
                        if (root == null) root = args[i]; else return null;
                        break;
                }
            }
        }
        catch { return null; }

        if (root == null)
        {
            if (o.Mode != "validate") return null;
            root = o.OutDir;
        }
        o.Root = root;
        if (o.Opportunities && o.Mode == "transform") o.Mode = "analyze";
        return o;
    }

    private static string CombinePatterns(string existing, string value)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0) return existing;
        return string.IsNullOrWhiteSpace(existing) ? value : existing.Trim() + "," + value;
    }

    // ------------------------------------------------------------------ file collection
    private static readonly HashSet<string> BaseServiceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", ".idea", ".cfgclean", "bin", "obj",
    };

    // Unity regenerates these folders; they never contain hand-written source worth cleaning.
    private static readonly HashSet<string> UnityServiceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Library", "Temp", "Logs", "UserSettings", "MemoryCaptures", "Recordings", "Build", "Builds",
    };

    private static List<FileEntry> Collect(string root, string? excludeDir, Options o)
    {
        var list = new List<FileEntry>();
        if (File.Exists(root))
        {
            var f = new FileInfo(root);
            list.Add(new FileEntry(f.FullName, f.Length));
            return list;
        }
        var eo = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        string? ex = excludeDir == null ? null : excludeDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

        Regex[] includes = CompileGlobs(o.IncludePatterns);
        Regex[] excludes = CompileGlobs(o.ExcludePatterns);

        foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*.cs", eo))
        {
            string p = fi.FullName;
            if (ex != null && p.StartsWith(ex, StringComparison.OrdinalIgnoreCase)) continue;
            string rel = Path.GetRelativePath(root, p);
            if (IsServiceRelative(rel, o.IsUnity)) continue;
            if (!PassesFilters(rel, includes, excludes)) continue;
            list.Add(new FileEntry(p, fi.Length));
        }
        list.Sort((a, b) => b.Length.CompareTo(a.Length));
        return list;
    }

    private static bool IsServiceRelative(string relativePath, bool unity)
    {
        foreach (string segment in relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0) continue;
            if (BaseServiceDirs.Contains(segment)) return true;
            if (unity && UnityServiceDirs.Contains(segment)) return true;
        }
        return false;
    }

    private static string[] SplitPatterns(string? value)
        => (value ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();

    private static Regex[] CompileGlobs(string? patterns)
    {
        var list = new List<Regex>();
        foreach (string raw in SplitPatterns(patterns))
        {
            string pattern = raw.Replace('\\', '/');
            if (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern.Substring(2);
            if (pattern.Length > 0 && pattern[0] == '/') pattern = pattern.Substring(1);
            if (!pattern.Contains('/')) pattern = "**/" + pattern;

            var sb = new StringBuilder("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '*')
                {
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        i++;
                        if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                        {
                            i++;
                            sb.Append("(?:.*/)?");
                        }
                        else
                        {
                            sb.Append(".*");
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }
                }
                else if (c == '?')
                {
                    sb.Append("[^/]");
                }
                else
                {
                    sb.Append(Regex.Escape(c.ToString()));
                }
            }
            sb.Append('$');
            try
            {
                list.Add(new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
            catch
            {
                // A bad user pattern is ignored rather than failing the whole run.
            }
        }
        return list.ToArray();
    }

    private static bool PassesFilters(string relativePath, Regex[] includes, Regex[] excludes)
    {
        string path = relativePath.Replace('\\', '/');
        if (excludes.Length > 0 && excludes.Any(r => r.IsMatch(path))) return false;
        if (includes.Length == 0) return true;
        return includes.Any(r => r.IsMatch(path));
    }

    // ------------------------------------------------------------------ one file
    private static void ProcessFile(FileEntry fe, Options o, string outDir)
    {
        Interlocked.Increment(ref _scanned);
        bool wrote = false;
        try
        {
            if (fe.Length > (long)o.MaxFileMb * 1024 * 1024)
            {
                Interlocked.Increment(ref _tooBig);
                Log(LogLevel.Warn, "[TOO BIG] " + fe.Path);
            }
            else wrote = ProcessCore(fe, o, outDir);
        }
        catch (OperationCanceledException)
        {
            if (!Shutdown.IsCancellationRequested)
            {
                Interlocked.Increment(ref _timeouts);
                Log(LogLevel.Error, "[TIMEOUT] " + fe.Path);
            }
        }
        catch (SafetyAbortException ex) { Interlocked.Increment(ref _aborts); Log(LogLevel.Error, "[SAFETY ABORT] " + fe.Path + " :: " + ex.Message); }
        catch (Exception ex) { Interlocked.Increment(ref _errors); Log(LogLevel.Error, "[ERROR] " + fe.Path + " :: " + ex.GetType().Name + ": " + ex.Message); }

        if (!wrote && o.Apply && o.CopyUnchanged)
        {
            try
            {
                string dest = DestPath(fe.Path, outDir);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(fe.Path, dest, true);
                Interlocked.Increment(ref _copied);
            }
            catch (Exception ex) { Log(LogLevel.Error, "[COPY FAIL] " + fe.Path + " :: " + ex.Message); }
        }

        if (Settings.Current.Log == LogDetail.Verbose)
            Log(LogLevel.Verbose, (wrote ? "[OK] " : "[SKIP] ") + fe.Path);
    }

    private static bool ProcessCore(FileEntry fe, Options o, string outDir)
    {
        string text = ReadText(fe.Path, out Encoding enc);

        if (text.IndexOf("<auto-generated", StringComparison.Ordinal) >= 0)
        {
            Interlocked.Increment(ref _skippedGenerated);
            return false;
        }

        if (!HasCandidate(text, o.Fast))
        {
            Interlocked.Increment(ref _prefiltered);
            return false;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Shutdown.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(o.SoftTimeoutSec));
        var ct = cts.Token;

        var tree = CSharpSyntaxTree.ParseText(text, Opts, fe.Path, cancellationToken: ct);
        var err = FirstError(tree, ct);
        if (err != null)
        {
            Interlocked.Increment(ref _badInput);
            Log(LogLevel.Error, "[BAD INPUT] " + Describe(err, fe.Path));
            return false;
        }
        Interlocked.Increment(ref _parsedFiles);

        var root = tree.GetRoot(ct);
        string eol = text.Contains("\r\n") ? "\r\n" : "\n";

        // Iterate to a fixed point: inlining a proxy or substituting a constant field can expose
        // the next opportunity (BP1(x) -> BP2(x) -> ... -> x, K0 == K0 -> true).
        SyntaxNode current = root;
        bool anyChanged = false;
        int totalTransforms = 0;
        const int MaxPasses = 32;
        for (int pass = 0; pass < MaxPasses; pass++)
        {
            ct.ThrowIfCancellationRequested();
            var rw = new CfgRewriter(current, eol, advanced: !o.Fast, fast: o.Fast,
                                     proxy: o.Proxy, constLocals: !o.NoConstLocals, deadCode: o.DeadCode,
                                     stateMachine: o.StateMachine, constFold: o.ConstFolding,
                                     cleanup: o.Readability, rangeFold: o.RangeFolding,
                                     (v, n) => RecordExample(v, fe.Path, n), ct);
            var next = rw.Visit(current);

            for (int i = 0; i < Totals.Length; i++)
                if (rw.Counts[i] != 0) Interlocked.Add(ref Totals[i], rw.Counts[i]);

            totalTransforms += rw.TransformCount;
            if (next == null) break;
            if (!rw.Changed) break;
            anyChanged = true;
            if (ReferenceEquals(next, current)) break;
            current = next;
            if (totalTransforms >= Program.MaxTransformsPerFile) break;
        }

        if (!anyChanged) return false;
        Interlocked.Increment(ref _changedFiles);

        // analyze stays cheap; opportunities/diff need the actual rendered output to be useful.
        bool render = o.Apply || o.Opportunities || o.Diff;
        if (!render) return false;

        string output = o.Fast
            ? current.ToFullString()
            : current.NormalizeWhitespace(eol: eol).ToFullString();
        if (output == text) return false;

        var check = CSharpSyntaxTree.ParseText(output, Opts, fe.Path, cancellationToken: ct);
        var err2 = FirstError(check, ct);
        if (err2 != null)
        {
            Interlocked.Increment(ref _badOutput);
            Log(LogLevel.Error, "[BAD OUTPUT - file NOT written] " + Describe(err2, fe.Path));
            return false;
        }

        if (o.Compact)
        {
            output = CompactBlankLines(output, check, eol, ct);
            check = CSharpSyntaxTree.ParseText(output, Opts, fe.Path, cancellationToken: ct);
            err2 = FirstError(check, ct);
            if (err2 != null)
            {
                Interlocked.Increment(ref _badOutput);
                Log(LogLevel.Error, "[BAD OUTPUT after --compact - file NOT written] " + Describe(err2, fe.Path));
                return false;
            }
        }
        if (output == text) return false;

        var newCheck = check.GetRoot(ct);
        if (CountDecls(root) != CountDecls(newCheck))
        {
            Interlocked.Increment(ref _badOutput);
            Log(LogLevel.Error, "[DECL MISMATCH - file NOT written] " + fe.Path);
            return false;
        }
        if (CountDirectives(root) != CountDirectives(newCheck))
        {
            Interlocked.Increment(ref _badOutput);
            Log(LogLevel.Error, "[DIRECTIVE MISMATCH - file NOT written] " + fe.Path);
            return false;
        }

        if (o.Diff)
            DiffChunks.Enqueue(TextDiff.Unified(RelativePath(fe.Path), text, output));

        if (o.Apply && o.VerifyIdempotent)
        {
            Interlocked.Increment(ref _idemChecked);
            if (!IsIdempotent(output, eol, o, fe.Path, ct))
            {
                Interlocked.Increment(ref _idemBad);
                Log(LogLevel.Error, "[NOT IDEMPOTENT] " + fe.Path);
            }
        }

        ChangedStats.Add(new FileStat(RelativePath(fe.Path), fe.Length, enc.GetByteCount(output), totalTransforms));

        if (!o.Apply) return false;

        string dest = DestPath(fe.Path, outDir);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string tmp = dest + ".tmp";
        File.WriteAllText(tmp, output, enc);
        File.Move(tmp, dest, true);
        WrittenFiles.Enqueue(dest);
        Interlocked.Increment(ref _written);
        Interlocked.Add(ref _bytesIn, fe.Length);
        Interlocked.Add(ref _bytesOut, enc.GetByteCount(output));
        return true;
    }

    private static string RelativePath(string path)
    {
        try { return Path.GetRelativePath(_rootDir, path); }
        catch { return path; }
    }

    // Reparse the rendered output and confirm that a fresh pass finds nothing to do.
    private static bool IsIdempotent(string output, string eol, Options o, string path, CancellationToken ct)
    {
        try
        {
            var tree = CSharpSyntaxTree.ParseText(output, Opts, path, cancellationToken: ct);
            if (FirstError(tree, ct) != null) return true; // already reported as bad output
            SyntaxNode current = tree.GetRoot(ct);
            for (int pass = 0; pass < 3; pass++)
            {
                var rw = new CfgRewriter(current, eol, advanced: !o.Fast, fast: o.Fast,
                                         proxy: o.Proxy, constLocals: !o.NoConstLocals, deadCode: o.DeadCode,
                                         stateMachine: o.StateMachine, constFold: o.ConstFolding,
                                         cleanup: o.Readability, rangeFold: o.RangeFolding, null, ct);
                var next = rw.Visit(current);
                if (next == null || !rw.Changed || ReferenceEquals(next, current)) return true;
                current = next;
            }
            return false;
        }
        catch (OperationCanceledException) { return true; }
        catch (SafetyAbortException) { return false; }
        catch { return true; }
    }

    private static bool HasCandidate(string text, bool fast)
    {
        if (fast)
            return text.IndexOf("while", StringComparison.Ordinal) >= 0 ||
                   text.IndexOf("switch", StringComparison.Ordinal) >= 0;
        return text.IndexOf("while", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("switch", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("if", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("do", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("for", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("else", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("goto", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("continue", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("this.", StringComparison.Ordinal) >= 0 ||
               text.IndexOf('?') >= 0 ||
               text.IndexOf("return", StringComparison.Ordinal) >= 0 ||
               text.IndexOf("=>", StringComparison.Ordinal) >= 0;
    }

    private static int CountDecls(SyntaxNode root) => root.DescendantNodes().Count(n =>
        n is BaseTypeDeclarationSyntax || n is BaseMethodDeclarationSyntax ||
        n is BasePropertyDeclarationSyntax || n is BaseFieldDeclarationSyntax || n is DelegateDeclarationSyntax);

    private static int CountDirectives(SyntaxNode root)
        => root.DescendantTrivia(descendIntoTrivia: true).Count(t => t.IsDirective);

    // Removes blank lines but never a blank line that lives inside a multi-line token
    // (verbatim/interpolated strings) or a multi-line comment.
    private static string CompactBlankLines(string output, SyntaxTree tree, string eol, CancellationToken ct)
    {
        var root = tree.GetRoot(ct);
        var protectedLines = new HashSet<int>();

        foreach (var token in root.DescendantTokens())
        {
            if (token.Text.IndexOf('\n') < 0) continue;
            var span = tree.GetLineSpan(token.Span);
            for (int line = span.StartLinePosition.Line; line <= span.EndLinePosition.Line; line++)
                protectedLines.Add(line);
        }
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            if (!trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                continue;
            if (trivia.ToFullString().IndexOf('\n') < 0) continue;
            var span = tree.GetLineSpan(trivia.Span);
            for (int line = span.StartLinePosition.Line; line <= span.EndLinePosition.Line; line++)
                protectedLines.Add(line);
        }

        bool trailingNewline = output.EndsWith("\n", StringComparison.Ordinal);
        string normalized = output.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        var kept = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0 && !protectedLines.Contains(i)) continue;
            kept.Add(lines[i]);
        }

        string result = string.Join(eol, kept);
        if (trailingNewline && !result.EndsWith(eol, StringComparison.Ordinal)) result += eol;
        return result;
    }

    // Copy every non-C# file so the output folder is a complete project mirror.
    private static void MirrorNonCodeFiles(string root, string outDir, bool unity)
    {
        var eo = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        string outPrefix = Path.GetFullPath(outDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        string fullRoot = Path.GetFullPath(root);

        IEnumerable<FileInfo> all;
        try { all = new DirectoryInfo(fullRoot).EnumerateFiles("*", eo); }
        catch (Exception ex) { Log(LogLevel.Error, "[MIRROR FAIL] " + root + " :: " + ex.Message); return; }

        foreach (var fi in all)
        {
            string p = fi.FullName;
            try
            {
                if (p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                if (p.StartsWith(outPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsServiceRelative(Path.GetRelativePath(fullRoot, p), unity)) continue;
                if (IsSelfArtifactName(fi.Name)) continue;

                string dest = DestPath(p, outDir);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(p, dest, true);
                Interlocked.Increment(ref _copied);
            }
            catch (Exception ex) { Log(LogLevel.Error, "[MIRROR FAIL] " + p + " :: " + ex.Message); }
        }
    }

    private static bool IsSelfArtifactName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.StartsWith("_cfgclean_", StringComparison.OrdinalIgnoreCase)) return true;
        return name.Equals("cfgclean_report.txt", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("cfgclean_report.json", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("cfgclean_diff.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static string DestPath(string file, string outDir)
    {
        if (_outFile != null) return _outFile;
        string rel = Path.GetRelativePath(_rootDir, file);
        string dest = Path.GetFullPath(Path.Combine(outDir, rel));
        string prefix = Path.GetFullPath(outDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (!dest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new SafetyAbortException("destination escapes output directory: " + rel);
        return dest;
    }

    private static Diagnostic? FirstError(SyntaxTree t, CancellationToken ct)
        => t.GetDiagnostics(ct).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);

    private static string Describe(Diagnostic d, string file)
        => $"{file}({d.Location.GetLineSpan().StartLinePosition.Line + 1}): {d.Id} {d.GetMessage()}";

    private static string ReadText(string path, out Encoding enc)
    {
        byte[] b = File.ReadAllBytes(path);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
        { enc = new UTF8Encoding(true); return enc.GetString(b, 3, b.Length - 3); }
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
        { enc = new UnicodeEncoding(false, true); return enc.GetString(b, 2, b.Length - 2); }
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
        { enc = new UnicodeEncoding(true, true); return enc.GetString(b, 2, b.Length - 2); }
        try
        {
            enc = new UTF8Encoding(false, true);
            return enc.GetString(b);
        }
        catch (DecoderFallbackException)
        {
            enc = Encoding.Latin1;
            return enc.GetString(b);
        }
    }

    private static void RecordExample(Verdict v, string file, SyntaxNode n)
    {
        var q = Examples.GetOrAdd(v, _ => new ConcurrentQueue<string>());
        if (q.Count >= 40) return;
        int line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        q.Enqueue(file + ":" + line);
    }

    // ------------------------------------------------------------------ validation
    private static int ValidateFiles(List<FileEntry> files, Options o, string label, bool deleteInvalid)
    {
        int bad = 0;
        RunParallel(files, o.Threads, o.SoftTimeoutSec * 3,
            fe =>
            {
                try
                {
                    string text = ReadText(fe.Path, out _);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(Shutdown.Token);
                    cts.CancelAfter(TimeSpan.FromSeconds(o.SoftTimeoutSec));
                    var tree = CSharpSyntaxTree.ParseText(text, Opts, fe.Path, cancellationToken: cts.Token);
                    var err = FirstError(tree, cts.Token);
                    if (err != null)
                    {
                        Interlocked.Increment(ref bad);
                        Log(LogLevel.Error, "[INVALID] " + Describe(err, fe.Path));
                        if (deleteInvalid) { try { File.Delete(fe.Path); } catch { } }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (!Shutdown.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref bad);
                        Log(LogLevel.Error, "[INVALID/TIMEOUT] " + fe.Path);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref bad);
                    Log(LogLevel.Error, "[INVALID/ERR] " + fe.Path + " :: " + ex.GetType().Name + ": " + ex.Message);
                    if (deleteInvalid) { try { File.Delete(fe.Path); } catch { } }
                }
            },
            fe => { Interlocked.Increment(ref bad); Log(LogLevel.Error, "[HUNG in validate] " + fe.Path); },
            label, files.Count > 500);
        return bad;
    }

    // ------------------------------------------------------------------ worker pool
    private sealed class Worker
    {
        public Thread Thread = null!;
        public volatile int Index = -1;
        public long Started;
        public volatile bool Finished;
        public volatile bool Abandoned;
    }

    private static void RunParallel(List<FileEntry> items, int threads, int hardTimeoutSec,
        Action<FileEntry> body, Action<FileEntry> onHung, string label, bool progress)
    {
        if (items.Count == 0) return;
        int next = -1;
        long done = 0;
        var workers = new List<Worker>();
        var clock = Stopwatch.StartNew();

        void Spawn()
        {
            var w = new Worker();
            w.Thread = new Thread(() =>
            {
                while (!w.Abandoned)
                {
                    if (Shutdown.IsCancellationRequested) break;
                    int i = Interlocked.Increment(ref next);
                    if (i >= items.Count) break;
                    Volatile.Write(ref w.Started, Stopwatch.GetTimestamp());
                    w.Index = i;
                    try { body(items[i]); }
                    catch (Exception ex) { Log(LogLevel.Error, "[WORKER] " + ex.GetType().Name + ": " + ex.Message); }
                    w.Index = -1;
                    if (w.Abandoned) break; // watchdog already counted this item
                    long d = Interlocked.Increment(ref done);
                    int every = Settings.Current.Progress;
                    if (progress && every > 0 && d % every == 0)
                        WriteConsoleLine($"  {label}: {d}/{items.Count}  [{clock.Elapsed:mm\\:ss}]");
                }
                w.Finished = true;
            }, WorkerStack);
            w.Thread.IsBackground = true;
            w.Thread.Priority = ThreadPriority.BelowNormal;
            lock (workers) workers.Add(w);
            w.Thread.Start();
        }

        for (int i = 0; i < threads; i++) Spawn();

        while (true)
        {
            Thread.Sleep(200);
            bool anyActive = false;
            Worker[] snap;
            lock (workers) snap = workers.ToArray();
            foreach (var w in snap)
            {
                if (w.Finished || w.Abandoned) continue;
                anyActive = true;
                int idx = w.Index;
                if (idx < 0) continue;
                double secs = (Stopwatch.GetTimestamp() - Volatile.Read(ref w.Started)) / (double)Stopwatch.Frequency;
                if (secs > hardTimeoutSec && idx == w.Index)
                {
                    w.Abandoned = true;
                    onHung(items[idx]);
                    Interlocked.Increment(ref done);
                    Spawn();
                }
            }
            if (!anyActive) break;
        }
        if (progress && Settings.Current.Progress != 0)
            WriteConsoleLine($"  {label}: {Interlocked.Read(ref done)}/{items.Count}  [{clock.Elapsed:mm\\:ss}] - {L.T("progress.done")}");
    }

    // ------------------------------------------------------------------ report
    private enum LogLevel { Info, Warn, Error, Verbose }

    private static readonly object ConsoleLock = new object();

    private static void Log(string line) => Log(LogLevel.Info, line);

    private static void Log(LogLevel level, string line)
    {
        if (!ShouldLog(level)) return;
        LogLines.Enqueue(line);
        WriteConsoleLine(line);
    }

    private static bool ShouldLog(LogLevel level)
    {
        switch (Settings.Current.Log)
        {
            case LogDetail.Off: return false;
            case LogDetail.Errors: return level == LogLevel.Error;
            case LogDetail.Normal: return level != LogLevel.Verbose;
            default: return true;
        }
    }

    private static void WriteConsoleLine(string line)
    {
        lock (ConsoleLock)
        {
            try { Console.WriteLine(line); } catch { }
        }
    }

    private static void PrintStats(Options o)
    {
        Console.WriteLine();
        Console.WriteLine($"scanned={_scanned} prefiltered={_prefiltered} parsed={_parsedFiles} generated={_skippedGenerated}");
        Console.WriteLine($"changed={_changedFiles} written={_written} copied={_copied}");
        if (Interlocked.Read(ref _written) > 0)
            Console.WriteLine(string.Format(L.T("stats.size"), _bytesIn / 1024.0, _bytesOut / 1024.0));
        Console.WriteLine($"badInput={_badInput} badOutput={_badOutput} timeouts={_timeouts} hung={_hung} errors={_errors} aborts={_aborts} tooBig={_tooBig}");
        if (Interlocked.Read(ref _idemChecked) > 0)
            Console.WriteLine($"idempotent: checked={Interlocked.Read(ref _idemChecked)} nonIdempotent={Interlocked.Read(ref _idemBad)}");
        foreach (var v in Enum.GetValues(typeof(Verdict)).Cast<Verdict>())
        {
            if (v == Verdict.None) continue;
            long n = Interlocked.Read(ref Totals[(int)v]);
            if (n != 0) Console.WriteLine($"  {v,-22} {n,9}   {L.T("v." + v)}");
        }
        if (!o.Apply) Console.WriteLine(L.T("stats.analyzeNote"));
    }

    private static void WriteReport(string path, Options o)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Format(L.T("report.title"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine($"scanned={_scanned} prefiltered={_prefiltered} parsed={_parsedFiles} generated={_skippedGenerated} changed={_changedFiles} written={_written} copied={_copied}");
            sb.AppendLine($"badInput={_badInput} badOutput={_badOutput} timeouts={_timeouts} hung={_hung} errors={_errors} aborts={_aborts} tooBig={_tooBig}");
            if (o.Mode != "validate")
                sb.AppendLine($"unity={(o.IsUnity ? "on" : "off")} source={o.UnitySource} meta={o.UnityMetaWith}/{o.UnityMetaTotal} deadCode={(o.DeadCode ? "on" : "off")}");
            if (Interlocked.Read(ref _idemChecked) > 0)
                sb.AppendLine($"idempotent: checked={Interlocked.Read(ref _idemChecked)} nonIdempotent={Interlocked.Read(ref _idemBad)}");
            if (Interlocked.Read(ref _written) > 0)
                sb.AppendLine(string.Format(L.T("stats.size"), _bytesIn / 1024.0, _bytesOut / 1024.0));
            sb.AppendLine();
            foreach (var v in Enum.GetValues(typeof(Verdict)).Cast<Verdict>())
            {
                if (v == Verdict.None) continue;
                long n = Interlocked.Read(ref Totals[(int)v]);
                if (n == 0 && !Examples.ContainsKey(v)) continue;
                sb.AppendLine($"{v}: {n}  - {L.T("v." + v)}");
                if (Examples.TryGetValue(v, out var q))
                    foreach (var ex in q) sb.AppendLine("    " + ex);
            }
            sb.AppendLine();
            sb.AppendLine(L.T("report.log"));
            foreach (var l in LogLines) sb.AppendLine(l);
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }
        catch (Exception ex) { Console.Error.WriteLine("Could not write report: " + ex.Message); }
    }

    private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { WriteIndented = true };

    private static void WriteJsonReport(string path, Options o, Stopwatch sw)
    {
        try
        {
            var verdicts = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var v in Enum.GetValues(typeof(Verdict)).Cast<Verdict>())
            {
                if (v == Verdict.None) continue;
                long n = Interlocked.Read(ref Totals[(int)v]);
                if (n != 0) verdicts[v.ToString()] = n;
            }

            var top = ChangedStats
                .OrderByDescending(s => s.In - s.Out)
                .ThenBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .Select(s => new { path = s.Path, bytesIn = s.In, bytesOut = s.Out, saved = s.In - s.Out, transforms = s.Transforms })
                .ToArray();

            var data = new
            {
                tool = "CfgClean",
                version = 3,
                generatedAt = DateTime.Now.ToString("o"),
                mode = o.Mode,
                root = _rootDir,
                output = o.Apply ? _outDir : null,
                options = new
                {
                    fast = o.Fast,
                    proxy = o.Proxy,
                    constLocals = !o.NoConstLocals,
                    copyUnchanged = o.CopyUnchanged,
                    deadCode = o.DeadCode,
                    stateMachine = o.StateMachine,
                    constFold = o.ConstFolding,
                    cleanup = o.Readability,
                    rangeFold = o.RangeFolding,
                    compact = o.Compact,
                    diff = o.Diff,
                    json = o.Json,
                    verifyIdempotent = o.VerifyIdempotent,
                    threads = o.Threads,
                    timeoutSec = o.SoftTimeoutSec,
                    maxMb = o.MaxFileMb,
                    include = o.IncludePatterns,
                    exclude = o.ExcludePatterns
                },
                unity = new
                {
                    mode = o.Unity.ToString().ToLowerInvariant(),
                    detected = o.IsUnity,
                    source = o.UnitySource,
                    withMeta = o.UnityMetaWith,
                    total = o.UnityMetaTotal,
                    deadCode = o.DeadCode
                },
                elapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
                totals = new
                {
                    scanned = _scanned,
                    prefiltered = _prefiltered,
                    parsed = _parsedFiles,
                    generated = _skippedGenerated,
                    changed = _changedFiles,
                    written = _written,
                    copied = _copied,
                    badInput = _badInput,
                    badOutput = _badOutput,
                    timeouts = _timeouts,
                    hung = _hung,
                    errors = _errors,
                    aborts = _aborts,
                    tooBig = _tooBig,
                    bytesIn = _bytesIn,
                    bytesOut = _bytesOut
                },
                idempotency = new
                {
                    checkedFiles = Interlocked.Read(ref _idemChecked),
                    nonIdempotent = Interlocked.Read(ref _idemBad)
                },
                verdicts,
                topFiles = top,
                log = LogLines.ToArray()
            };

            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOpts), new UTF8Encoding(true));
        }
        catch (Exception ex) { Console.Error.WriteLine("Could not write JSON report: " + ex.Message); }
    }
}
