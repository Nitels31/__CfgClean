// CfgClean v3 - light/dark theming for the WinForms windows.
//
// WinForms does not follow the Windows app theme on its own, so the picker and the settings
// window are colored explicitly. The command line and the reports are unaffected.
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class Theme
{
    internal static readonly Color DarkWindow = Color.FromArgb(31, 31, 31);
    internal static readonly Color DarkSurface = Color.FromArgb(37, 37, 38);
    internal static readonly Color DarkInput = Color.FromArgb(45, 45, 48);
    internal static readonly Color DarkText = Color.FromArgb(241, 241, 241);
    internal static readonly Color DarkMuted = Color.FromArgb(160, 160, 160);
    internal static readonly Color DarkBorder = Color.FromArgb(63, 63, 70);
    internal static readonly Color DarkButton = Color.FromArgb(51, 51, 55);
    internal static readonly Color DarkHover = Color.FromArgb(62, 62, 66);
    internal static readonly Color DarkAccent = Color.FromArgb(0, 95, 184);

    public static void Apply(Form form) => Apply(form, Settings.Current.Theme);

    public static void Apply(Form form, ThemeMode mode)
    {
        bool dark = mode == ThemeMode.Dark;
        form.SuspendLayout();
        ApplyControl(form, dark);
        foreach (Control child in form.Controls) ApplyTree(child, dark);
        form.ResumeLayout(true);
        ApplyTitleBar(form, dark);
    }

    // WinForms controls are nested (Form -> TabControl -> TabPage -> ...), so the whole tree must be visited.
    private static void ApplyTree(Control control, bool dark)
    {
        ApplyControl(control, dark);
        if (!IsContainer(control)) return;
        foreach (Control child in control.Controls) ApplyTree(child, dark);
    }

    private static bool IsContainer(Control control)
        => control is Form || control is TabControl || control is TabPage || control is GroupBox ||
           control is Panel || control is SplitContainer || control is UserControl;

    public static void ApplyLive(Control control)
        => ApplyLive(control, Settings.Current.Theme == ThemeMode.Dark);

    private static void ApplyLive(Control control, bool dark)
    {
        ApplyControl(control, dark);
        if (IsContainer(control))
            foreach (Control child in control.Controls) ApplyLive(child, dark);
        if (control is Form form) ApplyTitleBar(form, dark);
    }

    private static void ApplyControl(Control control, bool dark)
    {
        Color window = dark ? DarkWindow : SystemColors.Control;
        Color surface = dark ? DarkSurface : SystemColors.Control;
        Color input = dark ? DarkInput : SystemColors.Window;
        Color text = dark ? DarkText : SystemColors.ControlText;
        Color muted = dark ? DarkMuted : SystemColors.GrayText;

        switch (control)
        {
            case Form form:
                form.BackColor = window;
                form.ForeColor = text;
                break;

            case ThemedTabControl themedTabs:
                themedTabs.BackColor = surface;
                themedTabs.ForeColor = text;
                themedTabs.SetDark(dark);
                break;

            case TabControl tabs:
                tabs.BackColor = surface;
                tabs.ForeColor = text;
                tabs.DrawMode = TabDrawMode.Normal;
                break;

            case TabPage page:
                page.UseVisualStyleBackColor = !dark;
                page.BackColor = dark ? DarkWindow : SystemColors.Control;
                page.ForeColor = text;
                break;

            case GroupBox group:
                group.BackColor = window;
                group.ForeColor = text;
                break;

            case Button button:
                button.UseVisualStyleBackColor = !dark;
                button.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.Standard;
                button.BackColor = dark ? DarkButton : SystemColors.Control;
                button.ForeColor = text;
                if (dark)
                {
                    button.FlatAppearance.BorderColor = DarkBorder;
                    button.FlatAppearance.MouseOverBackColor = DarkHover;
                }
                break;

            case TextBox box:
                box.BackColor = input;
                box.ForeColor = text;
                box.BorderStyle = dark ? BorderStyle.FixedSingle : BorderStyle.Fixed3D;
                break;

            case ComboBox combo:
                combo.BackColor = input;
                combo.ForeColor = text;
                if (combo is ThemedComboBox themed)
                {
                    themed.SetDark(dark);
                }
                else
                {
                    combo.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.Standard;
                }
                break;

            case NumericUpDown number:
                number.BackColor = input;
                number.ForeColor = text;
                number.BorderStyle = dark ? BorderStyle.FixedSingle : BorderStyle.Fixed3D;
                break;

            case ListBox list:
                list.BackColor = input;
                list.ForeColor = text;
                list.BorderStyle = dark ? BorderStyle.FixedSingle : BorderStyle.Fixed3D;
                break;

            case ThemedCheckBox themedCheck:
                themedCheck.ForeColor = text;
                themedCheck.SetDark(dark);
                break;

            case CheckBox check:
                check.BackColor = dark ? DarkWindow : Color.Transparent;
                check.ForeColor = text;
                check.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.System;
                if (dark)
                {
                    check.FlatAppearance.BorderColor = DarkBorder;
                    check.FlatAppearance.CheckedBackColor = DarkAccent;
                    check.FlatAppearance.MouseOverBackColor = DarkHover;
                    check.FlatAppearance.MouseDownBackColor = DarkHover;
                }
                break;

            case RadioButton radio:
                radio.BackColor = dark ? DarkWindow : Color.Transparent;
                radio.ForeColor = text;
                radio.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.System;
                if (dark)
                {
                    radio.FlatAppearance.BorderColor = DarkBorder;
                    radio.FlatAppearance.CheckedBackColor = DarkAccent;
                    radio.FlatAppearance.MouseOverBackColor = DarkHover;
                    radio.FlatAppearance.MouseDownBackColor = DarkHover;
                }
                break;

            case LinkLabel link:
                link.BackColor = Color.Transparent;
                link.LinkColor = dark ? Color.FromArgb(120, 180, 255) : SystemColors.HotTrack;
                link.ActiveLinkColor = dark ? Color.FromArgb(160, 205, 255) : SystemColors.HotTrack;
                link.VisitedLinkColor = link.LinkColor;
                break;

            case Label label:
                label.BackColor = Color.Transparent;
                label.ForeColor = label.ForeColor == SystemColors.GrayText || label.ForeColor == DarkMuted
                    ? muted
                    : text;
                break;

            case PropertyGrid grid:
                grid.BackColor = input;
                grid.ForeColor = text;
                break;

            case TreeView tree:
                tree.BackColor = input;
                tree.ForeColor = text;
                tree.BorderStyle = dark ? BorderStyle.FixedSingle : BorderStyle.Fixed3D;
                break;
        }

        if (control is Panel || control is TableLayoutPanel || control is FlowLayoutPanel)
        {
            control.BackColor = window;
            control.ForeColor = text;
        }
    }

    private static void ApplyTitleBar(Form form, bool dark)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            int value = dark ? 1 : 0;
            int size = sizeof(int);
            int hr = DwmSetWindowAttribute(form.Handle, 20, ref value, size);
            if (hr != 0)
                hr = DwmSetWindowAttribute(form.Handle, 19, ref value, size);
            _ = hr; // cosmetic only: failure just keeps the default title bar
        }
        catch
        {
            // Older Windows builds simply keep the default title bar.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

// A ComboBox whose closed box and dropdown items follow the dark palette.
// The native behavior (keyboard, mouse, focus) is untouched: only the painting is replaced.
internal sealed class ThemedComboBox : ComboBox
{
    private const int WM_PAINT = 0x000F;

    public bool Dark { get; private set; }

    public ThemedComboBox()
    {
        // Owner-draw stays on forever. Toggling DrawMode recreates the native child
        // windows, and doing that from a combo notification handler crashes (0xC0000005).
        DrawMode = DrawMode.OwnerDrawFixed;
        DrawItem += DrawItemHandler;
    }

    public void SetDark(bool dark)
    {
        if (Dark == dark) return;
        Dark = dark;
        Invalidate();
    }

    private void DrawItemHandler(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        string text = GetItemText(Items[e.Index]) ?? "";

        if (!Dark)
        {
            // Owner-draw is always on, so the light theme has to be painted here too.
            e.DrawBackground();
            bool picked = (e.State & DrawItemState.Selected) != 0;
            TextRenderer.DrawText(e.Graphics, text, e.Font, e.Bounds,
                picked ? SystemColors.HighlightText : e.ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
            return;
        }

        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(selected ? Theme.DarkHover : Theme.DarkInput))
            e.Graphics.FillRectangle(back, e.Bounds);
        TextRenderer.DrawText(e.Graphics, text, e.Font, e.Bounds,
            Theme.DarkText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (Dark && m.Msg == WM_PAINT) PaintClosedBox();
    }

    // The native control ignores BackColor / ForeColor for DropDownList with visual styles,
    // so the closed part is repainted on top right after the native painting.
    private void PaintClosedBox()
    {
        using var g = Graphics.FromHwnd(Handle);
        var r = ClientRectangle;
        if (r.Width <= 0 || r.Height <= 0) return;

        using (var back = new SolidBrush(Theme.DarkInput))
            g.FillRectangle(back, r);
        using (var border = new Pen(Theme.DarkBorder))
            g.DrawRectangle(border, 0, 0, r.Width - 1, r.Height - 1);

        int button = SystemInformation.VerticalScrollBarWidth + 2;
        string text = (SelectedIndex >= 0 ? GetItemText(SelectedItem) : Text) ?? "";
        var textRect = new Rectangle(6, 0, Math.Max(0, r.Width - button - 8), r.Height);
        TextRenderer.DrawText(g, text, Font, textRect,
            Enabled ? Theme.DarkText : Theme.DarkMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        int cx = r.Width - button / 2 - 2;
        int cy = r.Height / 2;
        using (var arrow = new SolidBrush(Theme.DarkMuted))
            g.FillPolygon(arrow, new[]
            {
                new Point(cx - 4, cy - 2), new Point(cx + 4, cy - 2), new Point(cx, cy + 3),
            });
    }
}

// The native tab strip ignores BackColor and is painted after the Paint event, so in dark
// mode the whole header band is repainted from WndProc right after the native painting.
internal sealed class ThemedTabControl : TabControl
{
    private const int WM_PAINT = 0x000F;

    private bool _dark;

    public void SetDark(bool dark)
    {
        if (_dark == dark) return;
        _dark = dark;
        Invalidate();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (_dark && m.Msg == WM_PAINT) PaintChrome();
    }

    // Covers the native header band AND the themed page frame (left/right/bottom edges),
    // which is drawn by the TabControl itself and ignores BackColor as well.
    private void PaintChrome()
    {
        Rectangle page = DisplayRectangle;
        if (page.Width <= 0 || page.Height <= 0) return;

        using var g = Graphics.FromHwnd(Handle);
        using (var header = new SolidBrush(Theme.DarkSurface))
            g.FillRectangle(header, 0, 0, Width, page.Top);
        using (var frame = new SolidBrush(Theme.DarkWindow))
        {
            g.FillRectangle(frame, 0, page.Bottom, Width, Math.Max(0, Height - page.Bottom));
            g.FillRectangle(frame, 0, page.Top, page.Left, page.Height);
            g.FillRectangle(frame, page.Right, page.Top, Math.Max(0, Width - page.Right), page.Height);
        }

        for (int i = 0; i < TabCount; i++)
        {
            Rectangle r = GetTabRect(i);
            bool selected = i == SelectedIndex;
            using (var fill = new SolidBrush(selected ? Theme.DarkWindow : Theme.DarkSurface))
                g.FillRectangle(fill, r);
            TextRenderer.DrawText(g, TabPages[i].Text, Font, r,
                selected ? Theme.DarkText : Theme.DarkMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis);
        }
    }
}

// FlatStyle.Flat still paints the check glyph with the light system colors, so in dark mode
// the box, the check mark and the text are drawn by hand; clicks and keyboard work natively.
internal sealed class ThemedCheckBox : CheckBox
{
    private bool _dark;

    public ThemedCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void SetDark(bool dark)
    {
        if (_dark == dark) return;
        _dark = dark;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!_dark)
        {
            base.OnPaint(e);
            return;
        }

        Graphics g = e.Graphics;
        Color back = Parent?.BackColor ?? Theme.DarkWindow;
        using (var fill = new SolidBrush(back)) g.FillRectangle(fill, ClientRectangle);

        int box = Math.Min(13, Height);
        int top = Math.Max(0, (Height - box) / 2);
        var boxRect = new Rectangle(0, top, box, box);

        bool on = Checked;
        using (var fill = new SolidBrush(on ? Theme.DarkAccent : Theme.DarkInput))
            g.FillRectangle(fill, boxRect);
        using (var border = new Pen(on ? Theme.DarkAccent : Theme.DarkBorder))
            g.DrawRectangle(border, boxRect.X, boxRect.Y, boxRect.Width - 1, boxRect.Height - 1);

        if (on)
        {
            using var check = new Pen(Theme.DarkText, 1.6f);
            g.DrawLines(check, new[]
            {
                new Point(boxRect.Left + 3, boxRect.Top + box / 2),
                new Point(boxRect.Left + 5, boxRect.Top + box - 4),
                new Point(boxRect.Left + box - 3, boxRect.Top + 3),
            });
        }

        var textRect = new Rectangle(box + 4, 0, Math.Max(0, Width - box - 4), Height);
        TextRenderer.DrawText(g, Text, Font, textRect, Enabled ? Theme.DarkText : Theme.DarkMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g,
                new Rectangle(box + 4, 1, Math.Max(0, Width - box - 6), Math.Max(0, Height - 2)),
                Theme.DarkText, back);
    }
}
