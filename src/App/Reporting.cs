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

    // Optional per-file stages (Settings.ShowStage): shows where time goes so a long
    // file does not look like a hang. Console text stays English like all console output.
    private static int EffectiveStageSec(int stageSeconds, int fallbackSeconds)
        => stageSeconds > 0 ? stageSeconds : fallbackSeconds;

    private static HashSet<string> SplitNames(string? value)
        => new HashSet<string>(
            (value ?? "").Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0), StringComparer.Ordinal);

    private static void Stage(FileEntry fe, Stopwatch stageWatch, string stage)
    {
        if (!Settings.Current.ShowStage) return;
        WriteConsoleLine($"[STAGE] {RelativePath(fe.Path)} {stage} {stageWatch.Elapsed.TotalSeconds:F2}s");
    }

    private static void PrintStats(Options o)
    {
        Console.WriteLine();
        Console.WriteLine($"scanned={_scanned} prefiltered={_prefiltered} parsed={_parsedFiles} generated={_skippedGenerated} inaccessible={_inaccessible}");
        Console.WriteLine($"changed={_changedFiles} written={_written} copied={_copied}");
        if (Interlocked.Read(ref _written) > 0)
            Console.WriteLine(string.Format(L.E("stats.size"), _bytesIn / 1024.0, _bytesOut / 1024.0));
        Console.WriteLine($"badInput={_badInput} badOutput={_badOutput} timeouts={_timeouts} hung={_hung} errors={_errors} aborts={_aborts} tooBig={_tooBig}");
        if (Interlocked.Read(ref _idemChecked) > 0)
            Console.WriteLine($"idempotent: checked={Interlocked.Read(ref _idemChecked)} nonIdempotent={Interlocked.Read(ref _idemBad)}");
        foreach (var v in Enum.GetValues<Verdict>())
        {
            if (v == Verdict.None) continue;
            long n = Interlocked.Read(ref Totals[(int)v]);
            if (n != 0) Console.WriteLine($"  {v,-22} {n,9}   {L.E("v." + v)}");
        }
        if (!o.Apply) Console.WriteLine(L.E("stats.analyzeNote"));
    }

    private static void WriteReport(string path, Options o)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Format(L.E("report.title"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine($"scanned={_scanned} prefiltered={_prefiltered} parsed={_parsedFiles} generated={_skippedGenerated} inaccessible={_inaccessible} changed={_changedFiles} written={_written} copied={_copied}");
            sb.AppendLine($"badInput={_badInput} badOutput={_badOutput} timeouts={_timeouts} hung={_hung} errors={_errors} aborts={_aborts} tooBig={_tooBig}");
            if (o.Mode != "validate")
                sb.AppendLine($"csharp={o.CSharpVersion} unity={(o.IsUnity ? "on" : "off")} source={o.UnitySource} " +
                              $"meta={o.UnityMetaWith}/{o.UnityMetaTotal} deadCode={(o.DeadCode ? "on" : "off")}");
            if (Interlocked.Read(ref _idemChecked) > 0)
                sb.AppendLine($"idempotent: checked={Interlocked.Read(ref _idemChecked)} nonIdempotent={Interlocked.Read(ref _idemBad)}");
            if (Interlocked.Read(ref _written) > 0)
                sb.AppendLine(string.Format(L.E("stats.size"), _bytesIn / 1024.0, _bytesOut / 1024.0));
            sb.AppendLine();
            foreach (var v in Enum.GetValues<Verdict>())
            {
                if (v == Verdict.None) continue;
                long n = Interlocked.Read(ref Totals[(int)v]);
                if (n == 0 && !Examples.ContainsKey(v)) continue;
                sb.AppendLine($"{v}: {n}  - {L.E("v." + v)}");
                if (Examples.TryGetValue(v, out var q))
                    foreach (var ex in q) sb.AppendLine("    " + ex);
            }
            sb.AppendLine();
            sb.AppendLine(L.E("report.log"));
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
            foreach (var v in Enum.GetValues<Verdict>())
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
                toolVersion = ToolVersion,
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
                    mergeDeclarations = o.MergeDeclarations,
                    semanticDeep = o.SemanticDeep,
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
                    csharp = o.CSharpVersion,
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
                    deadCode = o.DeadCode,
                    specialDeadCode = o.UnitySpecialDeadCode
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
                    bytesOut = _bytesOut,
                    inaccessible = _inaccessible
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
