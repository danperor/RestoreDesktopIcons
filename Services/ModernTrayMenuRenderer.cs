using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 现代 Fluent 风格托盘右键菜单渲染器：
/// 自动跟随 Windows 浅色/深色系统主题，启用 Win11 原生 DWM 圆角与柔和阴影，
/// 替换原生 WinForms 灰底渐变菜单，不改变任何业务事件与状态逻辑。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
internal sealed class ModernTrayMenuRenderer : ToolStripProfessionalRenderer
{
    public const string PrimaryItemName = "tray_primary";
    public const string StatusGuardingItemName = "tray_status_guarding";
    public const string StatusPausedItemName = "tray_status_paused";
    public const string DangerItemName = "tray_danger";

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private static readonly bool IsWindows11OrGreater = Environment.OSVersion.Version.Build >= 22000;
    private static readonly Font RegularFont = new("Microsoft YaHei UI", 9.25f, FontStyle.Regular);
    private static readonly Font BoldFont = new("Microsoft YaHei UI", 9.25f, FontStyle.Bold);

    private TrayMenuPalette _palette;

    public ModernTrayMenuRenderer()
        : base(new NeutralColorTable())
    {
        RoundedEdges = false;
        _palette = ResolveSystemPalette();
    }

    public void RefreshTheme(ContextMenuStrip menu)
    {
        _palette = ResolveSystemPalette();
        ApplyPaletteRecursive(menu);
    }

    public void AttachToMenu(ContextMenuStrip menu)
    {
        menu.Renderer = this;
        StyleDropDownRecursive(menu);
        ApplyPaletteRecursive(menu);
        menu.Opening += (_, _) => RefreshTheme(menu);
    }

    private void StyleDropDownRecursive(ToolStripDropDown dropDown)
    {
        if (dropDown is ToolStripDropDownMenu ddMenu)
        {
            ddMenu.ShowImageMargin = false;
            ddMenu.ShowCheckMargin = true;
        }

        dropDown.Padding = new Padding(2, 5, 2, 5);
        dropDown.DropShadowEnabled = true;
        dropDown.Font = RegularFont;
        dropDown.HandleCreated += (_, _) => ApplyDwmChrome(dropDown);
        if (dropDown.IsHandleCreated)
        {
            ApplyDwmChrome(dropDown);
        }

        foreach (ToolStripItem item in dropDown.Items)
        {
            if (item is ToolStripSeparator sep)
            {
                sep.Margin = new Padding(0, 3, 0, 3);
                continue;
            }

            if (item is ToolStripMenuItem menuItem)
            {
                menuItem.Padding = new Padding(2, 4, 8, 4);
                if (menuItem.Name == PrimaryItemName)
                {
                    menuItem.Font = BoldFont;
                }

                if (menuItem.HasDropDownItems)
                {
                    menuItem.DropDown.Renderer = this;
                    StyleDropDownRecursive(menuItem.DropDown);
                }
            }
        }
    }

    private void ApplyPaletteRecursive(ToolStripDropDown dropDown)
    {
        dropDown.BackColor = _palette.MenuBackground;
        dropDown.ForeColor = _palette.TextPrimary;
        if (dropDown.IsHandleCreated)
        {
            ApplyDwmChrome(dropDown);
        }

        foreach (ToolStripItem item in dropDown.Items)
        {
            if (item is ToolStripMenuItem menuItem && menuItem.HasDropDownItems)
            {
                ApplyPaletteRecursive(menuItem.DropDown);
            }
        }
    }

    private void ApplyDwmChrome(ToolStripDropDown dropDown)
    {
        if (!IsWindows11OrGreater || !dropDown.IsHandleCreated) return;
        try
        {
            IntPtr hwnd = dropDown.Handle;
            int cornerPreference = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

            // DWMWA_BORDER_COLOR 使用 COLORREF (0x00BBGGRR)
            Color border = _palette.MenuBorder;
            int colorRef = border.R | (border.G << 8) | (border.B << 16);
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref colorRef, sizeof(int));
        }
        catch
        {
            // 非 Win11 或 DWM 不可用时静默降级
        }
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var bgBrush = new SolidBrush(_palette.MenuBackground);
        e.Graphics.FillRectangle(bgBrush, e.AffectedBounds);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        // 移除原生 WinForms 左侧灰色渐变栏，保持通透的现代卡片背景
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (IsWindows11OrGreater) return; // Win11 由 DWM 绘制原生圆角边框，避免直角重影

        var rect = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        using var pen = new Pen(_palette.MenuBorder, 1f);
        e.Graphics.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        Graphics g = e.Graphics;
        SmoothingMode prevSmoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        try
        {
            string name = e.Item.Name ?? string.Empty;
            if (name == StatusGuardingItemName || name == StatusPausedItemName)
            {
                Color pillFill = name == StatusGuardingItemName
                    ? _palette.StatusGuardingBg
                    : _palette.StatusPausedBg;
                var pillRect = new Rectangle(6, 2, e.Item.Width - 12, e.Item.Height - 4);
                using GraphicsPath path = CreateRoundedRectPath(pillRect, 6);
                using var brush = new SolidBrush(pillFill);
                g.FillPath(brush, path);
                return;
            }

            if (e.Item.Selected && e.Item.Enabled)
            {
                Color hoverFill = name == DangerItemName
                    ? _palette.DangerHoverBg
                    : _palette.ItemHoverBg;
                var hoverRect = new Rectangle(5, 1, e.Item.Width - 10, e.Item.Height - 2);
                using GraphicsPath path = CreateRoundedRectPath(hoverRect, 6);
                using var brush = new SolidBrush(hoverFill);
                g.FillPath(brush, path);
            }
        }
        finally
        {
            g.SmoothingMode = prevSmoothing;
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        string name = e.Item.Name ?? string.Empty;
        Color textColor = name switch
        {
            StatusGuardingItemName => _palette.StatusGuardingText,
            StatusPausedItemName => _palette.StatusPausedText,
            DangerItemName when e.Item.Enabled => _palette.DangerText,
            _ when !e.Item.Enabled => _palette.TextDisabled,
            _ => _palette.TextPrimary
        };

        TextRenderer.DrawText(
            e.Graphics,
            e.Text,
            e.TextFont,
            e.TextRectangle,
            textColor,
            e.TextFormat);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        Graphics g = e.Graphics;
        SmoothingMode prevSmoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        try
        {
            Rectangle bounds = e.ImageRectangle;
            int boxSize = 15;
            int x = bounds.X + (bounds.Width - boxSize) / 2;
            int y = bounds.Y + (bounds.Height - boxSize) / 2;
            var boxRect = new Rectangle(x, y, boxSize, boxSize);

            using GraphicsPath boxPath = CreateRoundedRectPath(boxRect, 4);
            using var fillBrush = new SolidBrush(e.Item.Enabled ? _palette.Accent : _palette.TextDisabled);
            g.FillPath(fillBrush, boxPath);

            using var checkPen = new Pen(Color.White, 1.8f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            var p1 = new PointF(x + 3.6f, y + 7.6f);
            var p2 = new PointF(x + 6.4f, y + 10.4f);
            var p3 = new PointF(x + 11.4f, y + 4.8f);
            g.DrawLines(checkPen, [p1, p2, p3]);
        }
        finally
        {
            g.SmoothingMode = prevSmoothing;
        }
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        Graphics g = e.Graphics;
        SmoothingMode prevSmoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        try
        {
            Color arrowColor = e.Item?.Enabled == false ? _palette.TextDisabled : _palette.Arrow;
            Rectangle r = e.ArrowRectangle;
            float cx = r.Left + r.Width / 2f;
            float cy = r.Top + r.Height / 2f;

            using var pen = new Pen(arrowColor, 1.5f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(pen,
            [
                new PointF(cx - 2.2f, cy - 4.0f),
                new PointF(cx + 2.2f, cy),
                new PointF(cx - 2.2f, cy + 4.0f)
            ]);
        }
        finally
        {
            g.SmoothingMode = prevSmoothing;
        }
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(_palette.Separator, 1f);
        e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
    }

    private static GraphicsPath CreateRoundedRectPath(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int diameter = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
        var arc = new Rectangle(bounds.X, bounds.Y, diameter, diameter);

        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static TrayMenuPalette ResolveSystemPalette()
    {
        bool useLight = true;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null)
            {
                object? val = key.GetValue("SystemUsesLightTheme") ?? key.GetValue("AppsUseLightTheme");
                if (val is int intVal)
                {
                    useLight = intVal != 0;
                }
            }
        }
        catch
        {
            useLight = true;
        }

        return useLight ? TrayMenuPalette.Light : TrayMenuPalette.Dark;
    }

    private readonly record struct TrayMenuPalette(
        Color MenuBackground,
        Color MenuBorder,
        Color ItemHoverBg,
        Color TextPrimary,
        Color TextDisabled,
        Color Accent,
        Color Arrow,
        Color Separator,
        Color DangerText,
        Color DangerHoverBg,
        Color StatusGuardingBg,
        Color StatusGuardingText,
        Color StatusPausedBg,
        Color StatusPausedText)
    {
        public static readonly TrayMenuPalette Light = new(
            MenuBackground: Color.FromArgb(255, 255, 255),
            MenuBorder: Color.FromArgb(226, 232, 240),
            ItemHoverBg: Color.FromArgb(239, 246, 255),
            TextPrimary: Color.FromArgb(15, 23, 42),
            TextDisabled: Color.FromArgb(148, 163, 184),
            Accent: Color.FromArgb(37, 99, 235),
            Arrow: Color.FromArgb(100, 116, 139),
            Separator: Color.FromArgb(226, 232, 240),
            DangerText: Color.FromArgb(220, 38, 38),
            DangerHoverBg: Color.FromArgb(254, 242, 242),
            StatusGuardingBg: Color.FromArgb(236, 253, 245),
            StatusGuardingText: Color.FromArgb(4, 120, 87),
            StatusPausedBg: Color.FromArgb(255, 251, 235),
            StatusPausedText: Color.FromArgb(180, 83, 9));

        public static readonly TrayMenuPalette Dark = new(
            MenuBackground: Color.FromArgb(30, 41, 59),
            MenuBorder: Color.FromArgb(51, 65, 85),
            ItemHoverBg: Color.FromArgb(51, 65, 85),
            TextPrimary: Color.FromArgb(248, 250, 252),
            TextDisabled: Color.FromArgb(100, 116, 139),
            Accent: Color.FromArgb(59, 130, 246),
            Arrow: Color.FromArgb(148, 163, 184),
            Separator: Color.FromArgb(51, 65, 85),
            DangerText: Color.FromArgb(248, 113, 113),
            DangerHoverBg: Color.FromArgb(69, 26, 26),
            StatusGuardingBg: Color.FromArgb(6, 78, 59),
            StatusGuardingText: Color.FromArgb(110, 231, 183),
            StatusPausedBg: Color.FromArgb(69, 26, 3),
            StatusPausedText: Color.FromArgb(252, 211, 77));
    }

    private sealed class NeutralColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => Color.Transparent;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Color.Transparent;
        public override Color MenuStripGradientBegin => Color.Transparent;
        public override Color MenuStripGradientEnd => Color.Transparent;
        public override Color ToolStripDropDownBackground => Color.Transparent;
        public override Color ImageMarginGradientBegin => Color.Transparent;
        public override Color ImageMarginGradientMiddle => Color.Transparent;
        public override Color ImageMarginGradientEnd => Color.Transparent;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
