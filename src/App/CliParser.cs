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

internal static partial class Program
{
    // ------------------------------------------------------------------ arguments
    private sealed class CliException : Exception
    {
        public CliException(string message) : base(message) { }
    }

    private static int AutoThreadCount() => Math.Clamp(Environment.ProcessorCount, 1, 16);

    private static int ParseIntFlag(string flag, string value)
    {
        if (!int.TryParse(value.Trim(), out int n))
            throw new CliException("option " + flag + " expects an integer, got '" + value + "'");
        return n;
    }

    // Boolean switches, keyed by their base name. "--name" sets true,
    // "--no-name" sets false; the setter decides what that means for the
    // field (a few options are stored inverted, e.g. NoConstLocals).
    private static readonly Dictionary<string, Action<Options, bool>> BoolFlags = new Dictionary<string, Action<Options, bool>>
    {
        ["copy-unchanged"] = (o, v) => o.CopyUnchanged = v,
        ["fast"] = (o, v) => o.Fast = v,
        ["proxy"] = (o, v) => o.Proxy = v,
        ["const-locals"] = (o, v) => o.NoConstLocals = !v,
        ["semantic-check"] = (o, v) => o.NoSemanticCheck = !v,
        ["opportunities"] = (o, v) => o.Opportunities = v,
        ["diff"] = (o, v) => o.Diff = v,
        ["json"] = (o, v) => o.Json = v,
        ["verify-idempotent"] = (o, v) => o.VerifyIdempotent = v,
        ["compact"] = (o, v) => o.Compact = v,
        ["preserve-formatting"] = (o, v) => o.PreserveFormatting = v,
        ["normalize-whitespace"] = (o, v) => o.PreserveFormatting = !v,
        ["strip-debug-log"] = (o, v) => o.StripDebugLog = v,
        ["strip-debug-logs"] = (o, v) => o.StripDebugLog = v,
        ["unity-remove-empty-callbacks"] = (o, v) => o.RemoveEmptyUnityCallbacks = v,
        ["remove-empty-unity-callbacks"] = (o, v) => o.RemoveEmptyUnityCallbacks = v,
        ["unity-safe-deep"] = (o, v) => o.UnitySafeDeep = v,
        ["unity-protect-yaml"] = (o, v) => o.UnityProtectYaml = v,
        ["unity-strip-editor"] = (o, v) => o.StripEditor = v,
        ["strip-editor"] = (o, v) => o.StripEditor = v,
        ["unity-il2cpp"] = (o, v) => o.UnityIl2Cpp = v,
        ["unity-hotpaths"] = (o, v) => { o.SemanticDeep = v; o.HotPathCache = v; o.HoistInvariants = v; },
        ["dead-code"] = (o, v) => o.DeadCodeOverride = v,
        ["merge-declarations"] = (o, v) => o.MergeDeclarations = v,
        ["semantic-deep"] = (o, v) => o.SemanticDeep = v,
        ["hot-path-cache"] = (o, v) => o.HotPathCache = v,
        ["hoist-invariants"] = (o, v) => o.HoistInvariants = v,
        ["foreach-to-for"] = (o, v) => o.ForeachToFor = v,
        ["reduce-allocations"] = (o, v) => o.ReduceAllocations = v,
        ["const-condition"] = (o, v) => o.ConstCondition = v,
        ["const-switch"] = (o, v) => o.ConstSwitch = v,
        ["identity-fold"] = (o, v) => o.IdentityFold = v,
        ["bool-fold"] = (o, v) => o.BoolFold = v,
        ["const-fields"] = (o, v) => o.ConstFields = v,
        ["empty-removal"] = (o, v) => o.EmptyRemoval = v,
        ["this-removal"] = (o, v) => o.ThisRemoval = v,
        ["else-flatten"] = (o, v) => o.ElseFlatten = v,
        ["trailing-jumps"] = (o, v) => o.TrailingJumps = v,
        ["goto-cleanup"] = (o, v) => o.GotoCleanup = v,
        ["unwrap-loops"] = (o, v) => o.UnwrapLoops = v,
        ["state-machine"] = (o, v) => o.StateMachine = v,
        ["const-fold"] = (o, v) => o.ConstFolding = v,
        ["const-folding"] = (o, v) => o.ConstFolding = v,
        ["cleanup"] = (o, v) => o.Readability = v,
        ["readability"] = (o, v) => o.Readability = v,
        ["range-fold"] = (o, v) => o.RangeFolding = v,
        ["range-folding"] = (o, v) => o.RangeFolding = v,
    };

    // Value switches. Handlers throw CliException with the flag name on bad
    // input, so a typo never degrades into a generic usage dump.
    private static readonly Dictionary<string, Action<Options, string>> ValueFlags = new Dictionary<string, Action<Options, string>>
    {
        ["out"] = (o, v) => o.OutDir = v,
        ["out-file"] = (o, v) => o.OutFile = v,
        ["threads"] = (o, v) => o.Threads = v.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase) || v.Trim() == "0"
            ? AutoThreadCount() : Math.Clamp(ParseIntFlag("--threads", v), 1, 64),
        ["timeout"] = (o, v) => o.SoftTimeoutSec = Math.Clamp(ParseIntFlag("--timeout", v), 5, 3600),
        ["max-mb"] = (o, v) => o.MaxFileMb = Math.Clamp(ParseIntFlag("--max-mb", v), 1, 500),
        ["timeout-parse"] = (o, v) => o.ParseTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-parse", v), 0, 3600),
        ["timeout-passes"] = (o, v) => o.PassesTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-passes", v), 0, 3600),
        ["timeout-render"] = (o, v) => o.RenderTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-render", v), 0, 3600),
        ["timeout-semantic"] = (o, v) => o.SemanticTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-semantic", v), 0, 3600),
        ["timeout-deep"] = (o, v) => o.DeepTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-deep", v), 0, 3600),
        ["timeout-idempotent"] = (o, v) => o.IdempotentTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-idempotent", v), 0, 3600),
        ["timeout-validate"] = (o, v) => o.ValidateTimeoutSec = Math.Clamp(ParseIntFlag("--timeout-validate", v), 0, 3600),
        ["lang"] = (o, v) => o.Language = L.Parse(v),
        ["log"] = (o, v) =>
        {
            string s = (v ?? "").Trim().ToLowerInvariant();
            if (s != "off" && s != "errors" && s != "error" && s != "normal" && s != "verbose" && s != "all")
                throw new CliException("option --log expects off|errors|normal|verbose, got '" + v + "'");
            o.Log = Settings.ParseLog(v);
        },
        ["progress"] = (o, v) => o.Progress = Settings.ParseProgress(v),
        ["csharp-docmode"] = (o, v) =>
        {
            if (!CSharpLanguage.TryNormalizeDocumentationMode(v, out string dm))
                throw new CliException("option --csharp-docmode expects none|parse|diagnose, got '" + v + "'");
            o.CSharpDocumentationMode = dm;
        },
        ["csharp-symbols"] = (o, v) => o.CSharpPreprocessorSymbols = v,
        ["protected-members"] = (o, v) => o.ProtectedMembers = v,
        ["protected-types"] = (o, v) => o.ProtectedTypes = v,
        ["theme"] = (o, v) => Settings.Current.Theme = Settings.ParseTheme(v),
        ["csharp"] = (o, v) =>
        {
            if (!CSharpLanguage.TryNormalize(v, out string version))
                throw new CliException("option --csharp expects 6|7|7.1|7.2|7.3|8|9|10|11|12|13|14|latest|preview, got '" + v + "'");
            o.CSharpVersion = version;
        },
        ["unity-preset"] = (o, v) =>
        {
            if (!o.TryApplyUnityPreset(v))
                throw new CliException("option --unity-preset expects safe|deep|release|preserve|hotpaths, got '" + v + "'");
            if (o.Unity == UnityMode.Auto) o.Unity = UnityMode.On;
        },
        ["unity"] = (o, v) =>
        {
            string s = (v ?? "").Trim().ToLowerInvariant();
            if (s != "auto" && s != "on" && s != "off" && s != "yes" && s != "no" && s != "true" && s != "false" && s != "unity" && s != "none")
                throw new CliException("option --unity expects auto|on|off, got '" + v + "'");
            o.Unity = Settings.ParseUnity(v);
        },
    };

    /// <summary>Usage text generated from the flag tables, so it cannot drift
    /// away from what the parser actually accepts.</summary>
    private static string BuildUsage()
    {
        var sb = new StringBuilder();
        sb.AppendLine("usage: CfgClean (no arguments = picker) | settings | --help | --version");
        sb.AppendLine("       CfgClean analyze|opportunities|transform|validate <root> [options] [-- <root>]");
        sb.AppendLine("options (every boolean below also accepts the --no- form):");
        foreach (string name in BoolFlags.Keys.OrderBy(x => x, StringComparer.Ordinal))
            sb.AppendLine("  --" + name);
        foreach (string name in ValueFlags.Keys.OrderBy(x => x, StringComparer.Ordinal))
            sb.AppendLine("  --" + name + " <value>");
        sb.AppendLine("  --include <globs>   (repeatable)");
        sb.AppendLine("  --exclude <globs>   (repeatable)");
        sb.AppendLine("  --no-console, --no-unity, --unity-auto");
        sb.Append("  default out: .\\cleaned");
        return sb.ToString();
    }

    private static Options? ParseArgs(string[] args, out string? error)
    {
        error = null;
        if (args.Length < 1) { error = "no mode given"; return null; }

        // CLI runs start from the documented defaults; only the interactive
        // picker (which synthesizes its own argument list) uses persisted
        // dialog settings.
        var s = _interactiveRun ? Settings.Current : new Settings();
        var o = Options.FromSettings(s, AutoThreadCount());
        o.Mode = args[0].ToLowerInvariant();
        if (o.Mode == "opportunities") { o.Opportunities = true; o.Mode = "analyze"; }
        if (o.Mode != "analyze" && o.Mode != "transform" && o.Mode != "validate")
        {
            error = "unknown mode '" + args[0] + "' (expected analyze, opportunities, transform or validate; run with --help)";
            return null;
        }

        string? root = null;
        bool includeSeen = false, excludeSeen = false, endOfOptions = false;
        try
        {
            for (int i = 1; i < args.Length; i++)
            {
                string tok = args[i];
                if (!endOfOptions && tok == "--") { endOfOptions = true; continue; }

                if (!endOfOptions && tok.StartsWith('-') && tok.Length > 1)
                {
                    string Next()
                    {
                        if (i + 1 >= args.Length)
                            throw new CliException("option " + tok + " requires a value");
                        return args[++i];
                    }

                    // One-off spellings that do not fit the --x / --no-x pattern.
                    if (tok == "--unity-auto") { o.Unity = UnityMode.Auto; continue; }
                    if (tok == "--no-unity") { o.Unity = UnityMode.Off; continue; }
                    if (tok == "--no-console") { Settings.Current.ShowConsole = false; continue; }
                    if (!tok.StartsWith("--", StringComparison.Ordinal))
                        throw new CliException("unknown option '" + tok + "' (run with --help)");

                    string name = tok.Substring(2);
                    bool negated = false;
                    string key = name;
                    if (name.StartsWith("no-", StringComparison.Ordinal) && !BoolFlags.ContainsKey(name))
                    {
                        key = name.Substring(3);
                        negated = true;
                    }

                    if (key == "include") { string v = Next(); o.IncludePatterns = includeSeen ? CombinePatterns(o.IncludePatterns, v) : v; includeSeen = true; continue; }
                    if (key == "exclude") { string v = Next(); o.ExcludePatterns = excludeSeen ? CombinePatterns(o.ExcludePatterns, v) : v; excludeSeen = true; continue; }

                    if (BoolFlags.TryGetValue(key, out var boolSetter)) { boolSetter(o, !negated); continue; }
                    if (!negated && ValueFlags.TryGetValue(key, out var valueSetter)) { valueSetter(o, Next()); continue; }
                    throw new CliException("unknown option '" + tok + "' (run with --help)");
                }

                if (root == null) root = tok;
                else throw new CliException("unexpected argument '" + tok + "': root is already '" + root + "'");
            }
        }
        catch (CliException ex)
        {
            error = ex.Message;
            return null;
        }

        if (root == null)
        {
            if (o.Mode != "validate") { error = "mode '" + o.Mode + "' requires a root path (run with --help)"; return null; }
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
}
