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
    // ------------------------------------------------------------------ validation
    private static int ValidateFiles(List<FileEntry> files, Options o, string label, bool deleteInvalid)
    {
        int bad = 0;
        RunParallel(files, o.Threads, EffectiveStageSec(o.ValidateTimeoutSec, o.SoftTimeoutSec) * 3,
            fe =>
            {
                try
                {
                    string text = SourceTextReader.ReadText(fe.Path, out _);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(Shutdown.Token);
                    cts.CancelAfter(TimeSpan.FromSeconds(EffectiveStageSec(o.ValidateTimeoutSec, o.SoftTimeoutSec)));
                    var tree = ParseTree(text, fe.Path, cts.Token);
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
}
