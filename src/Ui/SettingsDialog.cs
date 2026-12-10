// CfgClean v3 - the detailed settings dialog.
//
// A left navigation sidebar switches pages: General (language, theme, speed, output),
// Functions (rewrite passes), Project (C# version, Unity dead code), Performance and
// Filters. Pages are sized to fit without scrolling (the stock scrollbar is light
// even in the dark theme, so the layout simply never shows one).
using System;
using System.Drawing;
using System.Linq;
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

    private static ThemedComboBox MakeCombo()
        => new ThemedComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            DropDownHeight = 280,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Margin = new Padding(3, 5, 3, 5),
        };

    private static ThemedCheckBox MakeCheck()
        => new ThemedCheckBox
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
            AutoScroll = false,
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

    private static string ValueOfText(ComboBox box, string fallback)
        => box.SelectedItem is Item item && item.Value is string value ? value : fallback;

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
            ClientSize = new Size(920, 640),
        };

        // Left navigation sidebar + content host + bottom bar (no tab strip, no scrolling).
        var sidebar = new Panel { Location = new Point(0, 0), Size = new Size(196, 568) };
        var sidebarTitle = new Label
        {
            Text = "CfgClean",
            Font = HeaderFont,
            Location = new Point(22, 18),
            AutoSize = true,
        };
        sidebar.Controls.Add(sidebarTitle);

        var contentHost = new Panel { Location = new Point(196, 0), Size = new Size(724, 568) };
        var bottomBar = new Panel { Location = new Point(0, 568), Size = new Size(920, 72) };
        var pages = new Panel[5];
        var navButtons = new Button[5];
        int activePage = 0;
        ThemeMode currentMode = s.Theme;
        using var navRegularFont = new Font(Control.DefaultFont, FontStyle.Regular);
        using var navBoldFont = new Font(Control.DefaultFont, FontStyle.Bold);

        void RefreshNavStyles(ThemeMode mode)
        {
            bool dark = mode == ThemeMode.Dark;
            Color sidebarBack = dark ? Theme.DarkSurface : SystemColors.ControlDark;
            sidebar.BackColor = sidebarBack;
            bottomBar.BackColor = sidebarBack;
            for (int i = 0; i < navButtons.Length; i++)
            {
                var b = navButtons[i];
                bool active = i == activePage;
                b.BackColor = active ? (dark ? Theme.DarkAccent : SystemColors.Highlight) : sidebarBack;
                b.ForeColor = active ? Color.White : (dark ? Theme.DarkText : SystemColors.ControlText);
                b.Font = active ? navBoldFont : navRegularFont;
                b.FlatAppearance.BorderSize = 0;
                if (dark) b.FlatAppearance.MouseOverBackColor = active ? Theme.DarkAccent : Theme.DarkHover;
            }
        }

        void ShowPage(int index)
        {
            activePage = index;
            for (int i = 0; i < pages.Length; i++)
                pages[i].Visible = i == index;
            RefreshNavStyles(currentMode);
        }

        for (int i = 0; i < pages.Length; i++)
        {
            var page = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6), Visible = i == 0 };
            pages[i] = page;
            contentHost.Controls.Add(page);

            int captured = i;
            var nav = new Button
            {
                Location = new Point(10, 56 + i * 48),
                Size = new Size(176, 40),
                FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(14, 0, 0, 0),
            };
            nav.FlatAppearance.BorderSize = 0;
            nav.Click += (_, _) => ShowPage(captured);
            navButtons[i] = nav;
            sidebar.Controls.Add(nav);
        }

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
        var consoleEnglishHint = MakeHint();
        AddSpan(generalGrid, consoleEnglishHint);

        var outputHeader = MakeHeader();
        AddHeader(generalGrid, outputHeader);
        var verify = MakeCheck();
        var json = MakeCheck();
        var diff = MakeCheck();
        var compact = MakeCheck();
        var preserveFormatting = MakeCheck();
        var copyUnchanged = MakeCheck();

        // Two columns keep the page short enough to fit without a scrollbar.
        var outputChecks = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        outputChecks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        outputChecks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int row = 0; row < 3; row++)
            outputChecks.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outputChecks.Controls.Add(verify, 0, 0);
        outputChecks.Controls.Add(json, 1, 0);
        outputChecks.Controls.Add(diff, 0, 1);
        outputChecks.Controls.Add(compact, 1, 1);
        outputChecks.Controls.Add(copyUnchanged, 0, 2);
        outputChecks.Controls.Add(preserveFormatting, 1, 2);
        AddSpan(generalGrid, outputChecks);
        pages[0].Controls.Add(generalGrid);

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
        var mergeDecls = MakeCheck();
        var semanticDeep = MakeCheck();
        var semanticCheck = MakeCheck();
        var constCondition = MakeCheck();
        var constSwitch = MakeCheck();
        var identityFold = MakeCheck();
        var boolFold = MakeCheck();
        var constFields = MakeCheck();
        var emptyRemoval = MakeCheck();
        var thisRemoval = MakeCheck();
        var elseFlatten = MakeCheck();
        var trailingJumps = MakeCheck();
        var gotoCleanup = MakeCheck();
        var unwrapLoops = MakeCheck();
        var hotPathCache = MakeCheck();
        var hoistInvariants = MakeCheck();
        var foreachToFor = MakeCheck();
        var reduceAllocations = MakeCheck();
        foreach (var c in new[] { stateMachine, constFold, constLocals, proxy, cleanup, rangeFold, deadCode, mergeDecls, semanticDeep, semanticCheck, constCondition, constSwitch, identityFold, boolFold, constFields, emptyRemoval, thisRemoval, elseFlatten, trailingJumps, gotoCleanup, unwrapLoops, hotPathCache, hoistInvariants, foreachToFor, reduceAllocations })
            c.Margin = new Padding(3, 2, 3, 2);

        // Two columns keep all granular passes visible without scrolling.
        var functionChecks = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        functionChecks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        functionChecks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        void AddPair(Control left, Control? right)
        {
            int row = functionChecks.RowCount++;
            functionChecks.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            functionChecks.Controls.Add(left, 0, row);
            if (right != null) functionChecks.Controls.Add(right, 1, row);
        }
        AddPair(stateMachine, unwrapLoops);
        AddPair(constFold, constCondition);
        AddPair(constSwitch, identityFold);
        AddPair(constLocals, constFields);
        AddPair(boolFold, proxy);
        AddPair(cleanup, thisRemoval);
        AddPair(elseFlatten, trailingJumps);
        AddPair(emptyRemoval, gotoCleanup);
        AddPair(rangeFold, deadCode);
        AddPair(mergeDecls, semanticDeep);
        AddPair(semanticCheck, null);
        AddPair(hotPathCache, hoistInvariants);
        AddPair(foreachToFor, reduceAllocations);
        AddSpan(functionsGrid, functionChecks);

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

        pages[1].Controls.Add(functionsGrid);

        // ---------------------------------------------------------------- project
        var projectGrid = MakeGrid();
        var csharpHeader = MakeHeader();
        AddHeader(projectGrid, csharpHeader);
        var csharpBox = MakeCombo();
        var csharpLabel = AddRow(projectGrid, csharpBox);
        var csharpHint = MakeHint();
        AddSpan(projectGrid, csharpHint);
        var docModeBox = MakeCombo();
        var docModeLabel = AddRow(projectGrid, docModeBox);
        var symbolsBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var symbolsLabel = AddRow(projectGrid, symbolsBox);

        var unityHeader = MakeHeader();
        AddHeader(projectGrid, unityHeader);
        var unityPresetBox = MakeCombo();
        var unityPresetLabel = AddRow(projectGrid, unityPresetBox);
        var unityDeadCode = MakeCheck();
        AddSpan(projectGrid, unityDeadCode);
        var unityHint = MakeHint();
        AddSpan(projectGrid, unityHint);
        var projectHint = MakeHint();
        AddSpan(projectGrid, projectHint);

        var exceptionsHeader = MakeHeader();
        AddHeader(projectGrid, exceptionsHeader);
        var protectedMembersBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var protectedMembersLabel = AddRow(projectGrid, protectedMembersBox);
        var protectedTypesBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var protectedTypesLabel = AddRow(projectGrid, protectedTypesBox);
        pages[2].Controls.Add(projectGrid);

        // ---------------------------------------------------------------- performance
        var performanceGrid = MakeGrid();
        var limitsHeader = MakeHeader();
        AddHeader(performanceGrid, limitsHeader);
        var threadsBox = MakeNumber(0, 64);
        var timeoutBox = MakeNumber(5, 3600);
        var maxMbBox = MakeNumber(1, 500);
        var threadsLabel = AddRow(performanceGrid, threadsBox);
        var timeoutLabel = AddRow(performanceGrid, timeoutBox);
        var maxMbLabel = AddRow(performanceGrid, maxMbBox);
        var diagnosticsHeader = MakeHeader();
        AddHeader(performanceGrid, diagnosticsHeader);
        var showStage = MakeCheck();
        AddSpan(performanceGrid, showStage);

        var stageHeader = MakeHeader();
        AddHeader(performanceGrid, stageHeader);
        var parseTimeoutBox = MakeNumber(0, 3600);
        var parseTimeoutLabel = AddRow(performanceGrid, parseTimeoutBox);
        var passesTimeoutBox = MakeNumber(0, 3600);
        var passesTimeoutLabel = AddRow(performanceGrid, passesTimeoutBox);
        var renderTimeoutBox = MakeNumber(0, 3600);
        var renderTimeoutLabel = AddRow(performanceGrid, renderTimeoutBox);
        var semanticTimeoutBox = MakeNumber(0, 3600);
        var semanticTimeoutLabel = AddRow(performanceGrid, semanticTimeoutBox);
        var deepTimeoutBox = MakeNumber(0, 3600);
        var deepTimeoutLabel = AddRow(performanceGrid, deepTimeoutBox);
        var idempotentTimeoutBox = MakeNumber(0, 3600);
        var idempotentTimeoutLabel = AddRow(performanceGrid, idempotentTimeoutBox);
        var validateTimeoutBox = MakeNumber(0, 3600);
        var validateTimeoutLabel = AddRow(performanceGrid, validateTimeoutBox);
        foreach (var b in new[] { parseTimeoutBox, passesTimeoutBox, renderTimeoutBox, semanticTimeoutBox, deepTimeoutBox, idempotentTimeoutBox, validateTimeoutBox })
            b.Margin = new Padding(3, 2, 3, 2);
        var stageHint = MakeHint();
        AddSpan(performanceGrid, stageHint);
        pages[3].Controls.Add(performanceGrid);

        // ---------------------------------------------------------------- filters
        var filtersGrid = MakeGrid();
        var includeBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var excludeBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 5, 3, 5) };
        var includeLabel = AddRow(filtersGrid, includeBox);
        var excludeLabel = AddRow(filtersGrid, excludeBox);
        var patternsHint = MakeHint();
        AddSpan(filtersGrid, patternsHint);
        pages[4].Controls.Add(filtersGrid);

        // ---------------------------------------------------------------- bottom
        var hint = new Label
        {
            AutoSize = false,
            Location = new Point(16, 10),
            Size = new Size(540, 52),
            ForeColor = SystemColors.GrayText,
        };
        var reset = new Button { Location = new Point(580, 18), Size = new Size(100, 34) };
        var ok = new Button { DialogResult = DialogResult.OK, Location = new Point(692, 18), Size = new Size(100, 34) };
        var cancel = new Button { DialogResult = DialogResult.Cancel, Location = new Point(804, 18), Size = new Size(100, 34) };

        bottomBar.Controls.AddRange(new Control[] { hint, reset, ok, cancel });
        form.Controls.AddRange(new Control[] { sidebar, contentHost, bottomBar });

        console.Checked = s.ShowConsole;
        verify.Checked = s.VerifyIdempotent;
        json.Checked = s.JsonReport;
        diff.Checked = s.Diff;
        compact.Checked = s.Compact;
        preserveFormatting.Checked = s.PreserveFormatting;
        copyUnchanged.Checked = s.CopyUnchanged;

        stateMachine.Checked = s.StateMachine;
        constFold.Checked = s.ConstFolding;
        constLocals.Checked = s.ConstLocals;
        proxy.Checked = s.Proxy;
        cleanup.Checked = s.Readability;
        rangeFold.Checked = s.RangeFolding;
        deadCode.Checked = s.DeadCode;
        mergeDecls.Checked = s.MergeDeclarations;
        semanticDeep.Checked = s.SemanticDeep;
        semanticCheck.Checked = s.SemanticCheck;
        constCondition.Checked = s.ConstCondition;
        constSwitch.Checked = s.ConstSwitch;
        identityFold.Checked = s.IdentityFold;
        boolFold.Checked = s.BoolFold;
        constFields.Checked = s.ConstFields;
        emptyRemoval.Checked = s.EmptyRemoval;
        thisRemoval.Checked = s.ThisRemoval;
        elseFlatten.Checked = s.ElseFlatten;
        trailingJumps.Checked = s.TrailingJumps;
        gotoCleanup.Checked = s.GotoCleanup;
        unwrapLoops.Checked = s.UnwrapLoops;
        hotPathCache.Checked = s.HotPathCache;
        hoistInvariants.Checked = s.HoistInvariants;
        foreachToFor.Checked = s.ForeachToFor;
        reduceAllocations.Checked = s.ReduceAllocations;
        unityDeadCode.Checked = s.UnityRemoveDeadCode;

        showStage.Checked = s.ShowStage;
        threadsBox.Value = Math.Clamp(s.Threads, 0, 64);
        timeoutBox.Value = Math.Clamp(s.TimeoutSec, 5, 3600);
        maxMbBox.Value = Math.Clamp(s.MaxMb, 1, 500);
        parseTimeoutBox.Value = Math.Clamp(s.ParseTimeoutSec, 0, 3600);
        passesTimeoutBox.Value = Math.Clamp(s.PassesTimeoutSec, 0, 3600);
        renderTimeoutBox.Value = Math.Clamp(s.RenderTimeoutSec, 0, 3600);
        semanticTimeoutBox.Value = Math.Clamp(s.SemanticTimeoutSec, 0, 3600);
        deepTimeoutBox.Value = Math.Clamp(s.DeepTimeoutSec, 0, 3600);
        idempotentTimeoutBox.Value = Math.Clamp(s.IdempotentTimeoutSec, 0, 3600);
        validateTimeoutBox.Value = Math.Clamp(s.ValidateTimeoutSec, 0, 3600);
        includeBox.Text = s.IncludePatterns;
        excludeBox.Text = s.ExcludePatterns;
        protectedMembersBox.Text = s.ProtectedMembers;
        protectedTypesBox.Text = s.ProtectedTypes;
        symbolsBox.Text = s.CSharpPreprocessorSymbols;

        var tips = new ToolTip();
        bool rebuilding = false;
        void Rebuild()
        {
            rebuilding = true;
            UiLanguage lang = ValueOf(langBox, s.Language);
            ThemeMode theme = ValueOf(themeBox, s.Theme);
            bool fast = ValueOf(speedBox, s.Fast);
            LogDetail log = ValueOf(logBox, s.Log);
            int progress = ValueOf(progBox, s.Progress);
            string csharp = ValueOfText(csharpBox, s.CSharpVersion);
            string docMode = ValueOfText(docModeBox, s.CSharpDocumentationMode);
            string unityPreset = ValueOfText(unityPresetBox, s.UnityPreset);

            form.Text = L.T("settings.title", lang);
            navButtons[0].Text = L.T("settings.tab.general", lang);
            navButtons[1].Text = L.T("settings.tab.functions", lang);
            navButtons[2].Text = L.T("settings.tab.project", lang);
            navButtons[3].Text = L.T("settings.tab.performance", lang);
            navButtons[4].Text = L.T("settings.tab.filters", lang);

            langLabel.Text = L.T("settings.language", lang);
            csharpLabel.Text = L.T("settings.csharp", lang);
            csharpHint.Text = L.T("settings.csharpHint", lang);
            docModeLabel.Text = L.T("settings.csharpDocMode", lang);
            symbolsLabel.Text = L.T("settings.csharpSymbols", lang);
            themeLabel.Text = L.T("settings.theme", lang);
            speedLabel.Text = L.T("settings.speed", lang);
            logLabel.Text = L.T("settings.log", lang);
            progLabel.Text = L.T("settings.progress", lang);
            console.Text = L.T("settings.console", lang);
            consoleEnglishHint.Text = L.T("settings.consoleEnglish", lang);
            outputHeader.Text = L.T("settings.output", lang);

            verify.Text = L.T("settings.verify", lang);
            json.Text = L.T("settings.json", lang);
            diff.Text = L.T("settings.diff", lang);
            compact.Text = L.T("settings.compact", lang);
            preserveFormatting.Text = L.T("settings.preserveFormatting", lang);
            copyUnchanged.Text = L.T("settings.copyUnchanged", lang);

            functionsHeader.Text = L.T("settings.functions", lang);
            stateMachine.Text = L.T("settings.fn.stateMachine", lang);
            constFold.Text = L.T("settings.fn.constFold", lang);
            constLocals.Text = L.T("settings.constLocals", lang);
            proxy.Text = L.T("settings.proxy", lang);
            cleanup.Text = L.T("settings.fn.cleanup", lang);
            rangeFold.Text = L.T("settings.fn.rangeFold", lang);
            deadCode.Text = L.T("settings.fn.deadCode", lang);
            mergeDecls.Text = L.T("settings.fn.mergeDecls", lang);
            semanticDeep.Text = L.T("settings.fn.semanticDeep", lang);
            semanticCheck.Text = L.T("settings.fn.semanticCheck", lang);
            constCondition.Text = L.T("settings.fn.constCondition", lang);
            constSwitch.Text = L.T("settings.fn.constSwitch", lang);
            identityFold.Text = L.T("settings.fn.identityFold", lang);
            boolFold.Text = L.T("settings.fn.boolFold", lang);
            constFields.Text = L.T("settings.fn.constFields", lang);
            emptyRemoval.Text = L.T("settings.fn.emptyRemoval", lang);
            thisRemoval.Text = L.T("settings.fn.thisRemoval", lang);
            elseFlatten.Text = L.T("settings.fn.elseFlatten", lang);
            trailingJumps.Text = L.T("settings.fn.trailingJumps", lang);
            gotoCleanup.Text = L.T("settings.fn.gotoCleanup", lang);
            unwrapLoops.Text = L.T("settings.fn.unwrapLoops", lang);
            hotPathCache.Text = L.T("settings.fn.hotPathCache", lang);
            hoistInvariants.Text = L.T("settings.fn.hoistInvariants", lang);
            foreachToFor.Text = L.T("settings.fn.foreachToFor", lang);
            reduceAllocations.Text = L.T("settings.fn.reduceAllocations", lang);
            selectAll.Text = L.T("settings.selectAll", lang);
            selectNone.Text = L.T("settings.selectNone", lang);
            functionsHint.Text = L.T("settings.fn.hint", lang);
            exceptionsHeader.Text = L.T("settings.group.exceptions", lang);
            protectedMembersLabel.Text = L.T("settings.protectedMembers", lang);
            protectedTypesLabel.Text = L.T("settings.protectedTypes", lang);

            csharpHeader.Text = L.T("settings.group.csharp", lang);
            unityHeader.Text = L.T("settings.group.unity", lang);
            unityPresetLabel.Text = L.T("settings.unityPreset", lang);
            unityDeadCode.Text = L.T("settings.unityDeadCode", lang);
            unityHint.Text = L.T("settings.unityHint", lang);
            projectHint.Text = L.T("settings.projectHint", lang);

            limitsHeader.Text = L.T("settings.group.limits", lang);
            threadsLabel.Text = L.T("settings.threads", lang);
            timeoutLabel.Text = L.T("settings.timeout", lang);
            maxMbLabel.Text = L.T("settings.maxMb", lang);
            diagnosticsHeader.Text = L.T("settings.group.diagnostics", lang);
            showStage.Text = L.T("settings.showStage", lang);
            stageHeader.Text = L.T("settings.group.stageTimeouts", lang);
            parseTimeoutLabel.Text = L.T("settings.stage.parse", lang);
            passesTimeoutLabel.Text = L.T("settings.stage.passes", lang);
            renderTimeoutLabel.Text = L.T("settings.stage.render", lang);
            semanticTimeoutLabel.Text = L.T("settings.stage.semantic", lang);
            deepTimeoutLabel.Text = L.T("settings.stage.deep", lang);
            idempotentTimeoutLabel.Text = L.T("settings.stage.idempotent", lang);
            validateTimeoutLabel.Text = L.T("settings.stage.validate", lang);
            stageHint.Text = L.T("settings.stage.hint", lang);

            includeLabel.Text = L.T("settings.include", lang);
            excludeLabel.Text = L.T("settings.exclude", lang);
            patternsHint.Text = L.T("settings.patternsHint", lang);

            hint.Text = L.T("settings.hint", lang);
            ok.Text = L.T("common.ok", lang);
            cancel.Text = L.T("common.cancel", lang);
            reset.Text = L.T("common.reset", lang);

            tips.SetToolTip(langBox, L.T("settings.tip.language", lang));
            tips.SetToolTip(themeBox, L.T("settings.tip.theme", lang));
            tips.SetToolTip(speedBox, L.T("settings.tip.speed", lang));
            tips.SetToolTip(csharpBox, L.T("settings.tip.csharp", lang));
            tips.SetToolTip(unityDeadCode, L.T("settings.tip.unityDeadCode", lang));
            tips.SetToolTip(unityPresetBox, L.T("settings.tip.unityPreset", lang));
            tips.SetToolTip(logBox, L.T("settings.tip.log", lang));
            tips.SetToolTip(progBox, L.T("settings.tip.progress", lang));
            tips.SetToolTip(console, L.T("settings.tip.console", lang));
            tips.SetToolTip(verify, L.T("settings.tip.verify", lang));
            tips.SetToolTip(json, L.T("settings.tip.json", lang));
            tips.SetToolTip(diff, L.T("settings.tip.diff", lang));
            tips.SetToolTip(compact, L.T("settings.tip.compact", lang));
            tips.SetToolTip(preserveFormatting, L.T("settings.tip.preserveFormatting", lang));
            tips.SetToolTip(copyUnchanged, L.T("settings.tip.copyUnchanged", lang));
            tips.SetToolTip(stateMachine, L.T("settings.tip.stateMachine", lang));
            tips.SetToolTip(constFold, L.T("settings.tip.constFold", lang));
            tips.SetToolTip(constLocals, L.T("settings.tip.constLocals", lang));
            tips.SetToolTip(proxy, L.T("settings.tip.proxy", lang));
            tips.SetToolTip(cleanup, L.T("settings.tip.cleanup", lang));
            tips.SetToolTip(rangeFold, L.T("settings.tip.rangeFold", lang));
            tips.SetToolTip(deadCode, L.T("settings.tip.deadCode", lang));
            tips.SetToolTip(mergeDecls, L.T("settings.tip.mergeDecls", lang));
            tips.SetToolTip(semanticDeep, L.T("settings.tip.semanticDeep", lang));
            tips.SetToolTip(semanticCheck, L.T("settings.tip.semanticCheck", lang));
            tips.SetToolTip(constCondition, L.T("settings.tip.constCondition", lang));
            tips.SetToolTip(constSwitch, L.T("settings.tip.constSwitch", lang));
            tips.SetToolTip(identityFold, L.T("settings.tip.identityFold", lang));
            tips.SetToolTip(boolFold, L.T("settings.tip.boolFold", lang));
            tips.SetToolTip(constFields, L.T("settings.tip.constFields", lang));
            tips.SetToolTip(emptyRemoval, L.T("settings.tip.emptyRemoval", lang));
            tips.SetToolTip(thisRemoval, L.T("settings.tip.thisRemoval", lang));
            tips.SetToolTip(elseFlatten, L.T("settings.tip.elseFlatten", lang));
            tips.SetToolTip(trailingJumps, L.T("settings.tip.trailingJumps", lang));
            tips.SetToolTip(gotoCleanup, L.T("settings.tip.gotoCleanup", lang));
            tips.SetToolTip(unwrapLoops, L.T("settings.tip.unwrapLoops", lang));
            tips.SetToolTip(hotPathCache, L.T("settings.tip.hotPathCache", lang));
            tips.SetToolTip(hoistInvariants, L.T("settings.tip.hoistInvariants", lang));
            tips.SetToolTip(foreachToFor, L.T("settings.tip.foreachToFor", lang));
            tips.SetToolTip(reduceAllocations, L.T("settings.tip.reduceAllocations", lang));
            tips.SetToolTip(docModeBox, L.T("settings.tip.csharpDocMode", lang));
            tips.SetToolTip(symbolsBox, L.T("settings.tip.csharpSymbols", lang));
            tips.SetToolTip(parseTimeoutBox, L.T("settings.tip.stageTimeouts", lang));
            tips.SetToolTip(protectedMembersBox, L.T("settings.tip.protectedMembers", lang));
            tips.SetToolTip(protectedTypesBox, L.T("settings.tip.protectedTypes", lang));
            tips.SetToolTip(threadsBox, L.T("settings.tip.threads", lang));
            tips.SetToolTip(timeoutBox, L.T("settings.tip.timeout", lang));
            tips.SetToolTip(maxMbBox, L.T("settings.tip.maxMb", lang));
            tips.SetToolTip(showStage, L.T("settings.tip.showStage", lang));
            tips.SetToolTip(includeBox, L.T("settings.tip.include", lang));
            tips.SetToolTip(excludeBox, L.T("settings.tip.exclude", lang));
            tips.SetToolTip(reset, L.T("settings.tip.reset", lang));

            Fill(langBox,
                new Item(L.T("lang.auto", lang), UiLanguage.Auto),
                new Item(L.T("lang.en", lang), UiLanguage.English),
                new Item(L.T("lang.uk", lang), UiLanguage.Ukrainian),
                new Item(L.T("lang.de", lang), UiLanguage.German),
                new Item(L.T("lang.pl", lang), UiLanguage.Polish));

            Fill(csharpBox,
                CSharpLanguage.Names.Select(v => new Item("C# " + v, v)).ToArray());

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

            Fill(docModeBox,
                new Item(L.T("settings.docmode.none", lang), "none"),
                new Item(L.T("settings.docmode.parse", lang), "parse"),
                new Item(L.T("settings.docmode.diagnose", lang), "diagnose"));

            Fill(unityPresetBox,
                new Item(L.T("settings.preset.safe", lang), "safe"),
                new Item(L.T("settings.preset.deep", lang), "deep"),
                new Item(L.T("settings.preset.release", lang), "release"),
                new Item(L.T("settings.preset.preserve", lang), "preserve"),
                new Item(L.T("settings.preset.hotpaths", lang), "hotpaths"));

            SelectValue(langBox, lang);
            SelectValue(csharpBox, csharp);
            SelectValue(docModeBox, docMode);
            SelectValue(unityPresetBox, unityPreset);
            SelectValue(themeBox, theme);
            SelectValue(speedBox, fast);
            SelectValue(logBox, log);
            SelectValue(progBox, progress);
            rebuilding = false;
        }

        // A handler runs while the combo is still dispatching its own WM_COMMAND.
        // Mutating controls (or their native handles) from there can crash natively,
        // so everything is applied after the message has been processed.
        void Defer(Action action)
        {
            if (!form.IsHandleCreated) { action(); return; }
            try
            {
                form.BeginInvoke(new Action(() =>
                {
                    if (!form.IsDisposed) action();
                }));
            }
            catch (InvalidOperationException)
            {
                // The dialog was closed between the handle check and the invoke.
            }
        }

        langBox.SelectedIndexChanged += (_, _) => { if (!rebuilding) Defer(Rebuild); };
        themeBox.SelectedIndexChanged += (_, _) =>
        {
            if (rebuilding) return;
            ThemeMode mode = ValueOf(themeBox, s.Theme);
            Defer(() =>
            {
                currentMode = mode;
                Theme.Apply(form, mode);
                RefreshNavStyles(mode);
            });
        };
        selectAll.Click += (_, _) =>
        {
            foreach (var check in new[] { stateMachine, constFold, constLocals, proxy, cleanup, rangeFold, deadCode, mergeDecls, semanticDeep, semanticCheck, constCondition, constSwitch, identityFold, boolFold, constFields, emptyRemoval, thisRemoval, elseFlatten, trailingJumps, gotoCleanup, unwrapLoops, hotPathCache, hoistInvariants, foreachToFor, reduceAllocations })
                check.Checked = true;
        };
        selectNone.Click += (_, _) =>
        {
            foreach (var check in new[] { stateMachine, constFold, constLocals, proxy, cleanup, rangeFold, deadCode, mergeDecls, semanticDeep, semanticCheck, constCondition, constSwitch, identityFold, boolFold, constFields, emptyRemoval, thisRemoval, elseFlatten, trailingJumps, gotoCleanup, unwrapLoops, hotPathCache, hoistInvariants, foreachToFor, reduceAllocations })
                check.Checked = false;
        };

        Rebuild();
        Theme.Apply(form, ValueOf(themeBox, s.Theme));
        currentMode = ValueOf(themeBox, s.Theme);
        RefreshNavStyles(currentMode);

        // Restores every control on the page to a fresh Settings() default set.
        // Nothing is saved until OK is pressed, exactly like manual edits.
        void ApplyDefaults()
        {
            var d = new Settings();
            console.Checked = d.ShowConsole;
            verify.Checked = d.VerifyIdempotent;
            json.Checked = d.JsonReport;
            diff.Checked = d.Diff;
            compact.Checked = d.Compact;
            preserveFormatting.Checked = d.PreserveFormatting;
            copyUnchanged.Checked = d.CopyUnchanged;
            stateMachine.Checked = d.StateMachine;
            constFold.Checked = d.ConstFolding;
            constLocals.Checked = d.ConstLocals;
            proxy.Checked = d.Proxy;
            cleanup.Checked = d.Readability;
            rangeFold.Checked = d.RangeFolding;
            deadCode.Checked = d.DeadCode;
            mergeDecls.Checked = d.MergeDeclarations;
            semanticDeep.Checked = d.SemanticDeep;
            semanticCheck.Checked = d.SemanticCheck;
            constCondition.Checked = d.ConstCondition;
            constSwitch.Checked = d.ConstSwitch;
            identityFold.Checked = d.IdentityFold;
            boolFold.Checked = d.BoolFold;
            constFields.Checked = d.ConstFields;
            emptyRemoval.Checked = d.EmptyRemoval;
            thisRemoval.Checked = d.ThisRemoval;
            elseFlatten.Checked = d.ElseFlatten;
            trailingJumps.Checked = d.TrailingJumps;
            gotoCleanup.Checked = d.GotoCleanup;
            unwrapLoops.Checked = d.UnwrapLoops;
            hotPathCache.Checked = d.HotPathCache;
            hoistInvariants.Checked = d.HoistInvariants;
            foreachToFor.Checked = d.ForeachToFor;
            reduceAllocations.Checked = d.ReduceAllocations;
            unityDeadCode.Checked = d.UnityRemoveDeadCode;
            showStage.Checked = d.ShowStage;
            threadsBox.Value = Math.Clamp(d.Threads, 0, 64);
            timeoutBox.Value = Math.Clamp(d.TimeoutSec, 5, 3600);
            maxMbBox.Value = Math.Clamp(d.MaxMb, 1, 500);
            parseTimeoutBox.Value = Math.Clamp(d.ParseTimeoutSec, 0, 3600);
            passesTimeoutBox.Value = Math.Clamp(d.PassesTimeoutSec, 0, 3600);
            renderTimeoutBox.Value = Math.Clamp(d.RenderTimeoutSec, 0, 3600);
            semanticTimeoutBox.Value = Math.Clamp(d.SemanticTimeoutSec, 0, 3600);
            deepTimeoutBox.Value = Math.Clamp(d.DeepTimeoutSec, 0, 3600);
            idempotentTimeoutBox.Value = Math.Clamp(d.IdempotentTimeoutSec, 0, 3600);
            validateTimeoutBox.Value = Math.Clamp(d.ValidateTimeoutSec, 0, 3600);
            includeBox.Text = d.IncludePatterns;
            excludeBox.Text = d.ExcludePatterns;
            protectedMembersBox.Text = d.ProtectedMembers;
            protectedTypesBox.Text = d.ProtectedTypes;
            symbolsBox.Text = d.CSharpPreprocessorSymbols;
            SelectValue(langBox, d.Language);
            SelectValue(themeBox, d.Theme);
            SelectValue(speedBox, d.Fast);
            SelectValue(logBox, d.Log);
            SelectValue(progBox, d.Progress);
            SelectValue(csharpBox, d.CSharpVersion);
            SelectValue(docModeBox, d.CSharpDocumentationMode);
            SelectValue(unityPresetBox, d.UnityPreset);
            Rebuild();
            Theme.Apply(form, d.Theme);
            currentMode = d.Theme;
            RefreshNavStyles(d.Theme);
        }
        reset.Click += (_, _) => ApplyDefaults();

        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(owner) != DialogResult.OK) return false;

        s.Language = ValueOf(langBox, s.Language);
        s.Theme = ValueOf(themeBox, s.Theme);
        s.Fast = ValueOf(speedBox, s.Fast);
        s.Log = ValueOf(logBox, s.Log);
        s.Progress = ValueOf(progBox, s.Progress);
        s.CSharpVersion = ValueOfText(csharpBox, s.CSharpVersion);
        s.CSharpDocumentationMode = ValueOfText(docModeBox, s.CSharpDocumentationMode);
        s.UnityPreset = ValueOfText(unityPresetBox, s.UnityPreset);
        s.CSharpPreprocessorSymbols = symbolsBox.Text.Trim();

        s.ShowConsole = console.Checked;
        s.VerifyIdempotent = verify.Checked;
        s.JsonReport = json.Checked;
        s.Diff = diff.Checked;
        s.Compact = compact.Checked;
        s.PreserveFormatting = preserveFormatting.Checked;
        s.CopyUnchanged = copyUnchanged.Checked;

        s.StateMachine = stateMachine.Checked;
        s.ConstFolding = constFold.Checked;
        s.ConstLocals = constLocals.Checked;
        s.Proxy = proxy.Checked;
        s.Readability = cleanup.Checked;
        s.RangeFolding = rangeFold.Checked;
        s.DeadCode = deadCode.Checked;
        s.MergeDeclarations = mergeDecls.Checked;
        s.SemanticDeep = semanticDeep.Checked;
        s.SemanticCheck = semanticCheck.Checked;
        s.ConstCondition = constCondition.Checked;
        s.ConstSwitch = constSwitch.Checked;
        s.IdentityFold = identityFold.Checked;
        s.BoolFold = boolFold.Checked;
        s.ConstFields = constFields.Checked;
        s.EmptyRemoval = emptyRemoval.Checked;
        s.ThisRemoval = thisRemoval.Checked;
        s.ElseFlatten = elseFlatten.Checked;
        s.TrailingJumps = trailingJumps.Checked;
        s.GotoCleanup = gotoCleanup.Checked;
        s.UnwrapLoops = unwrapLoops.Checked;
        s.HotPathCache = hotPathCache.Checked;
        s.HoistInvariants = hoistInvariants.Checked;
        s.ForeachToFor = foreachToFor.Checked;
        s.ReduceAllocations = reduceAllocations.Checked;
        s.UnityRemoveDeadCode = unityDeadCode.Checked;

        s.Threads = (int)threadsBox.Value;
        s.TimeoutSec = (int)timeoutBox.Value;
        s.MaxMb = (int)maxMbBox.Value;
        s.ShowStage = showStage.Checked;
        s.ParseTimeoutSec = (int)parseTimeoutBox.Value;
        s.PassesTimeoutSec = (int)passesTimeoutBox.Value;
        s.RenderTimeoutSec = (int)renderTimeoutBox.Value;
        s.SemanticTimeoutSec = (int)semanticTimeoutBox.Value;
        s.DeepTimeoutSec = (int)deepTimeoutBox.Value;
        s.IdempotentTimeoutSec = (int)idempotentTimeoutBox.Value;
        s.ValidateTimeoutSec = (int)validateTimeoutBox.Value;
        s.IncludePatterns = includeBox.Text.Trim();
        s.ExcludePatterns = excludeBox.Text.Trim();
        s.ProtectedMembers = protectedMembersBox.Text.Trim();
        s.ProtectedTypes = protectedTypesBox.Text.Trim();

        s.Save();
        s.ApplyLanguage();
        return true;
    }
}
