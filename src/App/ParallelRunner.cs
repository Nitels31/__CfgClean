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
            // Normal priority on purpose: BelowNormal workers starve whenever the machine
            // is busy (e.g. an IDE language server saturating all cores) and a transform
            // then appears to hang for minutes while making almost no progress.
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
                    AbandonedFiles.TryAdd(items[idx].Path, 0);
                    onHung(items[idx]);
                    Interlocked.Increment(ref done);
                    Spawn();
                }
            }
            if (!anyActive) break;
        }
        if (progress && Settings.Current.Progress != 0)
            WriteConsoleLine($"  {label}: {Interlocked.Read(ref done)}/{items.Count}  [{clock.Elapsed:mm\\:ss}] - {L.E("progress.done")}");
    }
}
