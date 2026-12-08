using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopOrganizer.Services;

/// <summary>
/// 现代化托盘右键菜单 —— 完全自绘（OwnerDraw）：
/// 圆角窗口 + 系统阴影 + 自定义项绘制，摆脱默认 WinForms 外观。
/// </summary>
internal sealed class ModernContextMenu : ContextMenuStrip
{
    private const int CS_DROPSHADOW = 0x00020000;        // 窗口类阴影
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;                   // Win11 圆角

    public ModernContextMenu()
    {
        Renderer = new ModernMenuRenderer();
        Padding = new Padding(6, 6, 6, 6);
        ShowImageMargin = false;
        ShowCheckMargin = false;
        Font = ModernMenuStyle.Font;
        AutoSize = true;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW; // 开启系统投影，摆脱"方框感"
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TryRoundCorners(Handle);
    }

    /// <summary>Win11 下让弹出窗口使用系统圆角，与自绘圆角完美贴合。</summary>
    private static void TryRoundCorners(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || Environment.OSVersion.Version.Build < 22000)
            {
                return;
            }

            int pref = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch
        {
            // 旧系统忽略即可
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}

/// <summary>
/// 自绘菜单项：悬停胶囊高亮、图标/勾选、文字、右侧提示，全部手工绘制。
/// </summary>
internal sealed class ModernMenuItem : ToolStripMenuItem
{
    public const int ItemWidth = 248;
    public const int ItemHeight = 38;

    /// <summary>标题区（非交互，加粗灰色）。</summary>
    public bool IsHeader { get; set; }

    /// <summary>危险操作（退出），悬停红底红字。</summary>
    public bool Danger { get; set; }

    /// <summary>右侧灰色提示文字（如"实验"）。</summary>
    public string? Hint { get; set; }

    public ModernMenuItem(string text, Image? image = null) : base(text, image)
    {
        AutoSize = false;
        Size = new Size(ItemWidth, IsHeader ? 36 : ItemHeight);
        Padding = new Padding(0);
        Margin = new Padding(0);
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Invalidate(); // CheckOnClick 切换后立即重绘勾选状态
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var w = Width;
        var h = Height;

        // ── 标题区：只有一行粗体灰色文字 ──
        if (IsHeader)
        {
            var titleRect = new Rectangle(14, 0, w - 28, h);
            TextRenderer.DrawText(g, Text, ModernMenuStyle.HeaderFont, titleRect,
                ModernMenuStyle.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        var hover = (Selected || Pressed) && Enabled;

        // ── 悬停背景（胶囊圆角） ──
        if (hover)
        {
            var bgRect = new Rectangle(2, 2, w - 4, h - 4);
            using var brush = new SolidBrush(Danger ? ModernMenuStyle.DangerHoverBg : ModernMenuStyle.HoverBg);
            using var path = ModernMenuStyle.RoundedRect(bgRect, 6);
            g.FillPath(brush, path);
        }

        // ── 图标槽：勾选时画对勾徽标，否则画图标 ──
        var iconRect = new Rectangle(12, (h - 20) / 2, 20, 20);
        if (Checked)
        {
            DrawCheckBadge(g, iconRect);
        }
        else if (Image is not null)
        {
            g.DrawImage(Image, iconRect);
        }

        // ── 主文字 ──
        var textColor = !Enabled
            ? ModernMenuStyle.TextDisabled
            : Danger
                ? ModernMenuStyle.Danger
                : hover
                    ? ModernMenuStyle.Accent
                    : ModernMenuStyle.Text;

        var textRect = new Rectangle(40, 0, w - 54, h);
        TextRenderer.DrawText(g, Text, ModernMenuStyle.Font, textRect, textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        // ── 右侧提示 ──
        if (!string.IsNullOrEmpty(Hint))
        {
            var hintColor = hover ? ModernMenuStyle.Accent : ModernMenuStyle.TextMuted;
            var hintRect = new Rectangle(w - 96, 0, 82, h);
            TextRenderer.DrawText(g, Hint, ModernMenuStyle.Font, hintRect, hintColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Win11 风格勾选：强调色圆角方块 + 白色对勾。</summary>
    private static void DrawCheckBadge(Graphics g, Rectangle iconRect)
    {
        var r = new Rectangle(iconRect.X + 2, iconRect.Y + 2, 16, 16);
        using var bgBrush = new SolidBrush(ModernMenuStyle.Accent);
        using var path = ModernMenuStyle.RoundedRect(r, 4);
        g.FillPath(bgBrush, path);

        using var pen = new Pen(Color.White, 2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;
        g.DrawLines(pen, new[]
        {
            new PointF(cx - 4, cy + 0.5f),
            new PointF(cx - 1, cy + 3.5f),
            new PointF(cx + 4.5f, cy - 2.5f),
        });
    }
}

/// <summary>自绘分隔线：左右留白、细淡线。</summary>
internal sealed class ModernMenuSeparator : ToolStripSeparator
{
    public ModernMenuSeparator()
    {
        AutoSize = false;
        Size = new Size(ModernMenuItem.ItemWidth, 10);
        Margin = new Padding(0);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using var pen = new Pen(ModernMenuStyle.Separator, 1f);
        var y = Height / 2;
        g.DrawLine(pen, 12, y, Width - 12, y);
    }
}

/// <summary>统一视觉规范：颜色、字体、圆角路径。</summary>
internal static class ModernMenuStyle
{
    public static readonly Font Font = new("Microsoft YaHei UI", 9.5f);
    public static readonly Font HeaderFont = new("Microsoft YaHei UI", 10.5f, FontStyle.Bold);

    public static readonly Color Background = Color.FromArgb(0xFB, 0xFB, 0xFB);    // 弹层背景
    public static readonly Color Border = Color.FromArgb(0xE2, 0xE2, 0xE2);        // 弹层边框
    public static readonly Color Separator = Color.FromArgb(0xEC, 0xEC, 0xEC);     // 分隔线

    public static readonly Color Text = Color.FromArgb(0x1A, 0x1A, 0x1A);          // 主文字
    public static readonly Color TextMuted = Color.FromArgb(0x6B, 0x6B, 0x6B);     // 次级文字（标题/提示）
    public static readonly Color TextDisabled = Color.FromArgb(0xA6, 0xA6, 0xA6);  // 禁用

    public static readonly Color HoverBg = Color.FromArgb(0xE9, 0xF1, 0xFB);       // 悬停背景（强调色浅染）
    public static readonly Color Accent = Color.FromArgb(0x00, 0x78, 0xD4);        // Win11 蓝

    public static readonly Color Danger = Color.FromArgb(0xC4, 0x2B, 0x1C);        // 危险文字
    public static readonly Color DangerHoverBg = Color.FromArgb(0xFD, 0xED, 0xED); // 危险悬停背景

    public static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
