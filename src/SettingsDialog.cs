// CfgClean v3 - the detailed settings dialog.
//
// Tabs keep the window readable in every language: General (language, theme, speed, output),
// Functions (individual rewrite passes), Unity, Performance and Filters.
using System;
using System.Drawing;
using System.Windows.Forms;

internal static class SettingsDialog
{
    private sealed class Item
    {
        public readonly string Text;
        public readonly object Value;
        public Item(string text, object value) { Text = text; Value = value; }
        public override string ToString() => Text;
    }

    private static readonly Font HeaderFont = new Font(Control.DefaultFont, FontStyle.Bold);

    private static Label MakeLabel()
        => new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 9, 12, 4),
        };

    private static Label MakeHint()
        => new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(3, 8, 3, 4),
            MaximumSize = new Size(690, 0),
        };

    private static Label MakeHeader()
        => new Label
        {
            AutoSize = true,
            Font = HeaderFont,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 14, 3, 4),
        };

    private static ComboBox MakeCombo()
        => new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Margin = new Padding(3, 5, 3, 5),
        };

    private static CheckBox MakeCheck()
        => new CheckBox
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 5, 3, 5),
        };

    private static NumericUpDown MakeNumber(int min, int max)
        => new NumericUpDown
        {
            Minimum = min,
            Maximum = max,
            Width = 110,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 5, 3, 5),
        };

    private static TableLayoutPanel MakeGrid()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            ColumnCount = 2,
            Padding = new Padding(14, 10, 14, 10),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return grid;
    }

    private static Label AddRow(TableLayoutPanel grid, Control control)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = MakeLabel();
        grid.Controls.Add(label, 0, row);
        grid.Controls.Add(control, 1, row);
        return label;
    }

    private static void AddSpan(TableLayoutPanel grid, Control control)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(control, 0, row);
        grid.SetColumnSpan(control, 2);
    }

    private static void AddHeader(TableLayoutPanel grid, Label header)
        => AddSpan(grid, header);

    private static T ValueOf<T>(ComboBox box, T fallback) where T : struct
        => box.SelectedItem is Item item && item.Value is T value ? value : fallback;

    private static void SelectValue(ComboBox box, object value)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is Item item && Equals(item.Value, value))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private static void Fill(ComboBox box, params Item[] items)
    {
        box.Items.Clear();
        box.Items.AddRange(items);
    }

    // Returns true when the user pressed OK (the settings are already saved and applied).
    public static bool Show(IWin32Window? owner)
    {
        var s = Settings.Current;

        using var form = new Form
        {
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Font,
            ClientSize = new Size(800, 640),
        };

        var tabs = new TabControl
        {
            Location = new Point(12, 12),
            Size = new Size(776, 540),
            Padding = new Point(14, 6),
        };

        var generalPage = new TabPage();
        var functionsPage = new TabPage();
        var unityPage = new TabPage();
        var performancePage = new TabPage();
        var filtersPage = new TabPage();
        tabs.TabPages.AddRange(new[] { generalPage, functionsPage, unityPage, performancePage, filtersPage });

        // ---------------------------------------------------------------- general
        var generalGrid = MakeGrid();
        var langBox = MakeCombo();
        var themeBox = MakeCombo();
        var speedBox = MakeCombo();
        var logBox = MakeCombo();
        var progBox = MakeCombo();
        var console = MakeCheck();
        var langLabel = AddRow(generalGrid, langBox);
        var themeLabel = AddRow(generalGrid, themeBox);
        var speedLabel = AddRow(generalGrid, speedBox);
        var logLabel = AddRow(generalGrid, logBox);
        var progLabel = AddRow(generalGrid, progBox);
        AddSpan(generalGrid, console);

        var outputHeader = MakeHeader();
        AddHeader(generalGrid, outputHeader);
        var verify = MakeCheck();
        var json = MakeCheck();
        var diff = MakeCheck();
        var compact = MakeCheck();
        var copyUnchanged = MakeCheck();
        AddSpan(generalGrid, verify);
        AddSpan(generalGrid, json);
        AddSpan(generalGrid, diff);
        AddSpan(generalGrid, compact);
        AddSpan(generalGrid, copyUnchanged);
        generalPage.Controls.Add(generalGrid);

        // ---------------------------------------------------------------- functions
        var functionsGrid = MakeGrid();
        var functionsHeader = MakeHeader();
        AddHeader(functionsGrid, functionsHeader);

        var stateMachine = MakeCheck();
        var constFold = MakeCheck();
        var constLocals = MakeCheck();
        var proxy = MakeCheck();
        var cleanup = MakeCheck();
        var rangeFold = MakeCheck();
        var deadCode = MakeCheck();
        AddSpan(functionsGrid, stateMachine);
        AddSpan(functionsGrid, constFold);
        AddSpan(functionsGrid, constLocals);
        AddSpan(functionsGrid, proxy);
        AddSpan(functionsGrid, cleanup);
        AddSpan(functionsGrid, rangeFold);
        AddSpan(functionsGrid, deadCode);

        var selectButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 10, 3, 4),
        };
        var selectAll = new Button { AutoSize = true, MinimumSize = new Size(110, 30) };
        var selectNone = new Button { AutoSize = true, MinimumSize = new Size(110, 30) };
        selectButtons.Controls.AddRange(new Control[] { selectAll, selectNone });
        AddSpan(functionsGrid, selectButtons);

        var functionsHint = MakeHint();
        AddSpan(functionsGrid, functionsHint);
        functionsPage.Controls.Add(functionsGrid);

        // ---------------------------------------------------------------- unity
        var unityGrid = MakeGrid();
        var unityBox = MakeCombo();
        var unityLabel = AddRow(unityGrid, unityBox);
        var unityDeadCode = MakeCheck();
        AddSpan(unityGrid, unityDeadCode);
        var unityHint = MakeHint();
        AddSpan(unityGrid, unityHint);
        unityPage.Controls.Add(unityGrid);

        // ---------------------------------------------------------------- performance
        var performanceGrid = MakeGrid();
        var threadsBox = MakeNumber(0, 64);
        var timeoutBox = MakeNumber(5, 3600);
        var maxMbBox = MakeNumber(1, 500);
        var threadsLabel = AddRow(performanceGrid, threadsBox);
        var timeoutLabel = AddRow(performanceGrid, timeoutBox);
        var maxMbLabel = AddRow(performanceGrid, maxMbBox);
        performancePage.Controls.Add(performanceGrid);

        // ---------------------------------------------------------------- filters
        var filtersGrid = MakeGrid();
        var includeBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var excludeBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var includeLabel = AddRow(filtersGrid, includeBox);
        var excludeLabel = AddRow(filtersGrid, excludeBox);
        var patternsHint = MakeHint();
        AddSpan(filtersGrid, patternsHint);
        filtersPage.Controls.Add(filtersGrid);

        // ---------------------------------------------------------------- bottom
        var hint = new Label
        {
            AutoSize = false,
            Location = new Point(12, 562),
            Size = new Size(540, 48),
            ForeColor = SystemColors.GrayText,
        };
        var ok = new Button { DialogResult = DialogResult.OK, Location = new Point(574, 566), Size = new Size(100, 34) };
        var cancel = new Button { DialogResult = DialogResult.Cancel, Location = new Point(682, 566), Size = new Size(100, 34) };

        form.Controls.AddRange(new Control[] { tabs, hint, ok, cancel });

        console.Checked = s.ShowConsole;
        verify.Checked = s.VerifyIdempotent;
        json.Checked = s.JsonReport;
        diff.Checked = s.Diff;
        compact.Checked = s.Compact;
        copyUnchanged.Checked = s.CopyUnchanged;

        stateMachine.Checked = s.StateMachine;
        constFold.Checked = s.ConstFolding;
        constLocals.Checked = s.ConstLocals;
        proxy.Checked = s.Proxy;
        cleanup.Checked = s.Readability;
        rangeFold.Checked = s.RangeFolding;
        deadCode.Checked = s.DeadCode;

        unityDeadCode.Checked = s.UnityRemoveDeadCode;

        threadsBox.Value = Math.Clamp(s.Threads, 0, 64);
        timeoutBox.Value = Math.Clamp(s.TimeoutSec, 5, 3600);
        maxMbBox.Value = Math.Clamp(s.MaxMb, 1, 500);
        includeBox.Text = s.IncludePatterns;
        excludeBox.Text = s.ExcludePatterns;

        bool rebuilding = false;
        void Rebuild()
        {
            rebuilding = true;
            UiLanguage lang = ValueOf(langBox, s.Language);
            ThemeMode theme = ValueOf(themeBox, s.Theme);
            bool fast = ValueOf(speedBox, s.Fast);
            LogDetail log = ValueOf(logBox, s.Log);
            int progress = ValueOf(progBox, s.Progress);
            UnityMode unity = ValueOf(unityBox, s.Unity);

            form.Text = L.T("settings.title", lang);
            generalPage.Text = L.T("settings.tab.general", lang);
            functionsPage.Text = L.T("settings.tab.functions", lang);
            unityPage.Text = L.T("settings.tab.unity", lang);
            performancePage.Text = L.T("settings.tab.performance", lang);
            filtersPage.Text = L.T("settings.tab.filters", lang);

            langLabel.Text = L.T("settings.language", lang);
            themeLabel.Text = L.T("settings.theme", lang);
            speedLabel.Text = L.T("settings.speed", lang);
            logLabel.Text = L.T("settings.log", lang);
            progLabel.Text = L.T("settings.progress", lang);
            console.Text = L.T("settings.console", lang);
            outputHeader.Text = L.T("settings.output", lang);

            verify.Text = L.T("settings.verify", lang);
            json.Text = L.T("settings.json", lang);
            diff.Text = L.T("settings.diff", lang);
            compact.Text = L.T("settings.compact", lang);
            copyUnchanged.Text = L.T("settings.copyUnchanged", lang);

            functionsHeader.Text = L.T("settings.functions", lang);
            stateMachine.Text = L.T("settings.fn.stateMachine", lang);
            constFold.Text = L.T("settings.fn.constFold", lang);
            constLocals.Text = L.T("settings.constLocals", lang);
            proxy.Text = L.T("settings.proxy", lang);
            cleanup.Text = L.T("settings.fn.cleanup", lang);
            rangeFold.Text = L.T("settings.fn.rangeFold", lang);
            deadCode.Text = L.T("settings.fn.deadCode", lang);
            selectAll.Text = L.T("settings.selectAll", lang);
            selectNone.Text = L.T("settings.selectNone", lang);
            functionsHint.Text = L.T("settings.fn.hint", lang);

            unityLabel.Text = L.T("settings.unity", lang);
            unityDeadCode.Text = L.T("settings.unityDeadCode", lang);
            unityHint.Text = L.T("settings.unityHint", lang);

            threadsLabel.Text = L.T("settings.threads", lang);
            timeoutLabel.Text = L.T("settings.timeout", lang);
            maxMbLabel.Text = L.T("settings.maxMb", lang);

            includeLabel.Text = L.T("settings.include", lang);
            excludeLabel.Text = L.T("settings.exclude", lang);
            patternsHint.Text = L.T("settings.patternsHint", lang);

            hint.Text = L.T("settings.hint", lang);
            ok.Text = L.T("common.ok", lang);
            cancel.Text = L.T("common.cancel", lang);

            Fill(langBox,
                new Item(L.T("lang.auto", lang), UiLanguage.Auto),
                new Item(L.T("lang.en", lang), UiLanguage.English),
                new Item(L.T("lang.uk", lang), UiLanguage.Ukrainian),
                new Item(L.T("lang.de", lang), UiLanguage.German),
                new Item(L.T("lang.pl", lang), UiLanguage.Polish));

            Fill(themeBox,
                new Item(L.T("theme.light", lang), ThemeMode.Light),
                new Item(L.T("theme.dark", lang), ThemeMode.Dark));

            Fill(speedBox,
                new Item(L.T("speed.fast", lang), true),
                new Item(L.T("speed.normal", lang), false));

            Fill(logBox,
                new Item(L.T("log.off", lang), LogDetail.Off),
                new Item(L.T("log.errors", lang), LogDetail.Errors),
                new Item(L.T("log.normal", lang), LogDetail.Normal),
                new Item(L.T("log.verbose", lang), LogDetail.Verbose));

            Fill(progBox,
                new Item(L.T("prog.1", lang), 1),
                new Item(L.T("prog.100", lang), 100),
                new Item(L.T("prog.1000", lang), 1000),
                new Item(L.T("prog.0", lang), 0));

            Fill(unityBox,
                new Item(L.T("unity.auto", lang), UnityMode.Auto),
                new Item(L.T("unity.on", lang), UnityMode.On),
                new Item(L.T("unity.off", lang), UnityMode.Off));

            SelectValue(langBox, lang);
            SelectValue(themeBox, theme);
            SelectValue(speedBox, fast);
            SelectValue(logBox, log);
            SelectValue(progBox, progress);
            SelectValue(unityBox, unity);
            rebuilding = false;
        }

        langBox.SelectedIndexChanged += (_, _) => { if (!rebuilding) Rebuild(); };
        themeBox.SelectedIndexChanged += (_, _) =>
        {
            if (!rebuilding)
                Theme.Apply(form, ValueOf(themeBox, s.Theme));
        };
        selectAll.Click += (_, _) =>
        {
            foreach (var check in new[] { stateMachine, constFold, constLocals, proxy, cleanup, rangeFold, deadCode })
                check.Checked = true;
        };
        selectNone.Click += (_, _) =>
        {
            foreach (var check in new[] { stateMachine, constFold, constLocals, proxy, cleanup, rangeFold, deadCode })
                check.Checked = false;
        };

        Rebuild();
        Theme.Apply(form, ValueOf(themeBox, s.Theme));

        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(owner) != DialogResult.OK) return false;

        s.Language = ValueOf(langBox, s.Language);
        s.Theme = ValueOf(themeBox, s.Theme);
        s.Fast = ValueOf(speedBox, s.Fast);
        s.Log = ValueOf(logBox, s.Log);
        s.Progress = ValueOf(progBox, s.Progress);
        s.Unity = ValueOf(unityBox, s.Unity);

        s.ShowConsole = console.Checked;
        s.VerifyIdempotent = verify.Checked;
        s.JsonReport = json.Checked;
        s.Diff = diff.Checked;
        s.Compact = compact.Checked;
        s.CopyUnchanged = copyUnchanged.Checked;

        s.StateMachine = stateMachine.Checked;
        s.ConstFolding = constFold.Checked;
        s.ConstLocals = constLocals.Checked;
        s.Proxy = proxy.Checked;
        s.Readability = cleanup.Checked;
        s.RangeFolding = rangeFold.Checked;
        s.DeadCode = deadCode.Checked;
        s.UnityRemoveDeadCode = unityDeadCode.Checked;

        s.Threads = (int)threadsBox.Value;
        s.TimeoutSec = (int)timeoutBox.Value;
        s.MaxMb = (int)maxMbBox.Value;
        s.IncludePatterns = includeBox.Text.Trim();
        s.ExcludePatterns = excludeBox.Text.Trim();

        s.Save();
        s.ApplyLanguage();
        return true;
    }
}
