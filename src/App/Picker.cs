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
    // ------------------------------------------------------------------ interactive (Windows Explorer)
    private static bool IsInteractive(string s)
        => s.Equals("gui", StringComparison.OrdinalIgnoreCase) ||
           s.Equals("pick", StringComparison.OrdinalIgnoreCase) ||
           s.Equals("interactive", StringComparison.OrdinalIgnoreCase);

    private enum TargetKind { File, Folder, Settings, Cancel }

    // No command line -> ask whether to clean one file or a whole folder, then run.
    private static int RunInteractive()
    {
        _interactiveRun = true;
        try { Application.EnableVisualStyles(); } catch { }
        ApplyConsoleVisibility();

        while (true)
        {
            var kind = AskTargetKind();
            switch (kind)
            {
                case TargetKind.Cancel:
                    Console.WriteLine(L.E("common.cancelled"));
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

    // Asked only after the source and destination have been chosen, right before the run.
    // Console output is always English, so the question stays English in every UI language.
    // Enter (or a hidden console) means auto-detect from project markers / .meta coverage.
    private static UnityMode AskUnityMode()
    {
        if (!_consoleVisible) return UnityMode.Auto;
        Console.Write(L.E("unity.ask"));
        string? answer;
        try { answer = Console.ReadLine(); }
        catch { return UnityMode.Auto; }
        switch ((answer ?? "").Trim().ToLowerInvariant())
        {
            case "y": case "yes": return UnityMode.On;
            case "n": case "no": return UnityMode.Off;
            default: return UnityMode.Auto;
        }
    }

    private static string UnityArg(UnityMode mode)
        => mode == UnityMode.On ? "on" : mode == UnityMode.Off ? "off" : "auto";

    private static int RunInteractiveFolder()
    {
        Console.WriteLine(L.E("folder.step1"));
        string? src = PickFolder(L.T("folder.step1"), null, L.E("folder.step1"));
        if (src == null) { Console.WriteLine(L.E("common.cancelled")); return 0; }

        Console.WriteLine(L.E("folder.step2"));
        string? dst = PickFolder(L.T("folder.step2"),
                                 Path.GetDirectoryName(Path.GetFullPath(src).TrimEnd('\\', '/')),
                                 L.E("folder.step2"));
        if (dst == null) { Console.WriteLine(L.E("common.cancelled")); return 0; }

        if (SamePath(src, dst))
        {
            MessageBox.Show(L.T("msg.sameFolder"), "CfgClean", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        Console.WriteLine(L.E("io.sourceFolder") + src);
        Console.WriteLine(L.E("io.destFolder") + dst);
        Console.WriteLine();

        // Both folders are chosen; now ask about Unity before anything is processed.
        UnityMode unity = AskUnityMode();

        // Complete mirror of the source tree: changed files are rewritten, the rest are copied.
        int code = Run(new[] { "transform", src, "--out", dst, "--copy-unchanged", "--unity", UnityArg(unity) });
        ShowSummary(Path.Combine(dst, "_cfgclean_report.txt"), code);
        return code;
    }

    private static int RunInteractiveFile()
    {
        Console.WriteLine(L.E("file.step1"));
        using var open = new OpenFileDialog
        {
            Title = L.T("file.step1"),
            Filter = L.T("file.filter"),
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true,
        };
        if (open.ShowDialog() != DialogResult.OK) { Console.WriteLine(L.E("common.cancelled")); return 0; }
        string src = open.FileName;

        Console.WriteLine(L.E("file.step2"));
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
        if (save.ShowDialog() != DialogResult.OK) { Console.WriteLine(L.E("common.cancelled")); return 0; }
        string dst = save.FileName;

        if (SamePath(src, dst))
        {
            MessageBox.Show(L.T("msg.sameFile"), "CfgClean", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        Console.WriteLine(L.E("io.sourceFile") + src);
        Console.WriteLine(L.E("io.destFile") + dst);
        Console.WriteLine();

        // Source and destination are chosen; now ask about Unity before anything is processed.
        UnityMode unity = AskUnityMode();

        int code = Run(new[] { "transform", src, "--out-file", dst, "--copy-unchanged", "--unity", UnityArg(unity) });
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
            Console.WriteLine("\n" + L.E("summary.pressKey"));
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

    private static string? PickFolder(string title, string? initial, string? consoleTitle = null)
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
            Console.Error.WriteLine(string.Format(L.E("io.pickerFail"), ex.Message));
            Console.Write((consoleTitle ?? title) + ": ");
            string? s = Console.ReadLine();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
    }
}
