using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DesktopOrganizer.Services;

/// <summary>
/// 托盘菜单渲染器：只负责窗口背景与边框。
/// 菜单项、分隔线、勾选等全部由 OwnerDraw 项自绘（见 ModernMenu.cs）。
/// </summary>
internal sealed class ModernMenuRenderer : ToolStripProfessionalRenderer
{
    public ModernMenuRenderer() : base(new ModernColorTable())
    {
        RoundedEdges = false; // 圆角由自绘 + Win11 系统圆角共同实现
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        e.Graphics.Clear(ModernMenuStyle.Background);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        using var pen = new Pen(ModernMenuStyle.Border, 1f);
        using var path = ModernMenuStyle.RoundedRect(rect, 8);
        g.DrawPath(pen, path);
    }

    // 以下默认绘制全部交给 OwnerDraw 项，这里一律跳过，避免双重绘制。
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) { }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) { }
    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { }
}

/// <summary>供基类使用的配色表（自绘项不依赖它，仅为兜底）。</summary>
internal sealed class ModernColorTable : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => ModernMenuStyle.Background;
    public override Color MenuBorder => ModernMenuStyle.Border;
    public override Color ImageMarginGradientBegin => ModernMenuStyle.Background;
    public override Color ImageMarginGradientMiddle => ModernMenuStyle.Background;
    public override Color ImageMarginGradientEnd => ModernMenuStyle.Background;
    public override Color SeparatorDark => ModernMenuStyle.Separator;
    public override Color SeparatorLight => ModernMenuStyle.Separator;
    public override Color MenuItemBorder => Color.Transparent;
    public override Color MenuItemSelectedGradientBegin => ModernMenuStyle.HoverBg;
    public override Color MenuItemSelectedGradientEnd => ModernMenuStyle.HoverBg;
    public override Color MenuItemPressedGradientBegin => ModernMenuStyle.HoverBg;
    public override Color MenuItemPressedGradientEnd => ModernMenuStyle.HoverBg;
    public override Color CheckBackground => Color.Transparent;
    public override Color CheckPressedBackground => Color.Transparent;
    public override Color CheckSelectedBackground => Color.Transparent;
}
