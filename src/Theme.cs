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
    private static readonly Color DarkWindow = Color.FromArgb(30, 30, 30);
    private static readonly Color DarkSurface = Color.FromArgb(40, 40, 42);
    private static readonly Color DarkInput = Color.FromArgb(52, 52, 56);
    private static readonly Color DarkText = Color.FromArgb(238, 238, 238);
    private static readonly Color DarkMuted = Color.FromArgb(170, 170, 170);
    private static readonly Color DarkBorder = Color.FromArgb(78, 78, 84);
    private static readonly Color DarkButton = Color.FromArgb(60, 60, 64);
    private static readonly Color DarkHover = Color.FromArgb(74, 74, 80);

    public static void Apply(Form form) => Apply(form, Settings.Current.Theme);

    public static void Apply(Form form, ThemeMode mode)
    {
        bool dark = mode == ThemeMode.Dark;
        form.SuspendLayout();
        form.BackColor = dark ? DarkWindow : SystemColors.Control;
        form.ForeColor = dark ? DarkText : SystemColors.ControlText;
        foreach (Control child in form.Controls) ApplyControl(child, dark);
        form.ResumeLayout(true);
        ApplyTitleBar(form, dark);
    }

    public static void ApplyLive(Control control)
        => ApplyLive(control, Settings.Current.Theme == ThemeMode.Dark);

    private static void ApplyLive(Control control, bool dark)
    {
        ApplyControl(control, dark);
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

            case TabControl tabs:
                tabs.BackColor = surface;
                tabs.ForeColor = text;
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
                combo.FlatStyle = dark ? FlatStyle.Flat : FlatStyle.Standard;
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

            case CheckBox check:
                check.BackColor = Color.Transparent;
                check.ForeColor = text;
                check.FlatStyle = dark ? FlatStyle.Standard : FlatStyle.System;
                break;

            case RadioButton radio:
                radio.BackColor = Color.Transparent;
                radio.ForeColor = text;
                radio.FlatStyle = dark ? FlatStyle.Standard : FlatStyle.System;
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
            if (DwmSetWindowAttribute(form.Handle, 20, ref value, size) != 0)
                DwmSetWindowAttribute(form.Handle, 19, ref value, size);
        }
        catch
        {
            // Older Windows builds simply keep the default title bar.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
