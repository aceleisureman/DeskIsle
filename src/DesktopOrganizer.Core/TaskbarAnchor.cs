namespace DesktopOrganizer.Core;

public sealed class TaskbarAnchor
{
    /// <summary>输入、输出及显式面板尺寸均为物理像素；默认尺寸和间距按任务栏 DPI 缩放。</summary>
    public AnchorRects Compute(TaskbarSnapshot snap, int panelWidth = 0, int panelHeight = 0, bool centerPanel = false)
    {
        var bar = snap.Taskbar;
        var work = snap.WorkArea;
        if (bar.Width <= 0 || bar.Height <= 0 || work.Width <= 0 || work.Height <= 0)
            throw new ArgumentException("Taskbar and work area must have positive dimensions.", nameof(snap));
        var scale = double.IsFinite(snap.DpiScale) && snap.DpiScale > 0 ? Math.Clamp(snap.DpiScale, 0.5, 8) : 1;
        int Px(int dip) => Math.Max(1, (int)Math.Round(dip * scale));
        var edge = snap.DockEdge;
        var horizontal = edge is TaskbarEdge.Top or TaskbarEdge.Bottom;
        var length = horizontal ? bar.Width : bar.Height;
        var thickness = horizontal ? bar.Height : bar.Width;
        var inset = Math.Min(Px(4), Math.Max(0, (length - 1) / 2));
        var crossInset = Math.Min(Px(4), Math.Max(0, (thickness - 1) / 2));
        var buttonLength = Math.Min(Px(UiConstants.FakeButtonWidth), length - inset * 2);
        var buttonThickness = Math.Min(Px(UiConstants.FakeButtonMinHeight), thickness - crossInset * 2);
        var barBegin = horizontal ? bar.Left : bar.Top;
        var startBegin = horizontal ? snap.StartButton.Left : snap.StartButton.Top;
        var startEnd = horizontal ? snap.StartButton.Right : snap.StartButton.Bottom;
        var gap = Px(UiConstants.FakeButtonGapToStart);
        var begin = startBegin - gap - buttonLength;
        // 左对齐或竖向任务栏的开始按钮前方可能没有空位，避免把入口压在开始按钮上。
        if (begin < barBegin + inset) begin = startEnd + gap;
        begin = Math.Clamp(begin, barBegin + inset, barBegin + length - inset - buttonLength);
        var crossBegin = (horizontal ? bar.Top : bar.Left) + (thickness - buttonThickness) / 2;
        var hot = horizontal
            ? new ScreenRect(begin, crossBegin, begin + buttonLength, crossBegin + buttonThickness)
            : new ScreenRect(crossBegin, begin, crossBegin + buttonThickness, begin + buttonLength);

        var marginX = Math.Min(Px(UiConstants.PanelScreenMargin), Math.Max(0, (work.Width - 1) / 2));
        var marginY = Math.Min(Px(UiConstants.PanelScreenMargin), Math.Max(0, (work.Height - 1) / 2));
        var panelGap = Px(centerPanel ? Math.Max(UiConstants.PanelTaskbarGap, UiConstants.PanelScreenMargin)
            : UiConstants.PanelTaskbarGap);
        var minL = work.Left + (edge == TaskbarEdge.Left ? 0 : marginX);
        var maxR = work.Right - (edge == TaskbarEdge.Right ? 0 : marginX);
        var minT = work.Top + (edge == TaskbarEdge.Top ? 0 : marginY);
        var maxB = work.Bottom - (edge == TaskbarEdge.Bottom ? 0 : marginY);
        switch (edge)
        {
            case TaskbarEdge.Left: minL = Math.Max(minL, bar.Right + panelGap); break;
            case TaskbarEdge.Right: maxR = Math.Min(maxR, bar.Left - panelGap); break;
            case TaskbarEdge.Top: minT = Math.Max(minT, bar.Bottom + panelGap); break;
            case TaskbarEdge.Bottom: maxB = Math.Min(maxB, bar.Top - panelGap); break;
        }
        // 极小显示区域仍返回正尺寸；避免 Clamp 的上下限反转。
        if (maxR <= minL) { minL = work.Left; maxR = work.Right; }
        if (maxB <= minT) { minT = work.Top; maxB = work.Bottom; }
        var pw = Math.Min(panelWidth > 0 ? panelWidth : Px(UiConstants.PanelWidth), maxR - minL);
        var ph = Math.Min(panelHeight > 0 ? panelHeight : Px(UiConstants.PanelHeight), maxB - minT);
        var left = edge == TaskbarEdge.Left ? minL : edge == TaskbarEdge.Right ? maxR - pw
            : (centerPanel ? work.CenterX : hot.CenterX) - pw / 2;
        var top = edge == TaskbarEdge.Top ? minT : edge == TaskbarEdge.Bottom ? maxB - ph
            : (centerPanel ? work.CenterY : hot.CenterY) - ph / 2;
        left = Math.Clamp(left, minL, maxR - pw);
        top = Math.Clamp(top, minT, maxB - ph);
        return new AnchorRects { HotZone = hot, Panel = new ScreenRect(left, top, left + pw, top + ph) };
    }

    public AnchorRects? TryCompute(ITaskbarInfoProvider provider, int panelWidth = 0, int panelHeight = 0, bool centerPanel = false)
    {
        var snap = provider.TryGetSnapshot();
        return snap is null || !snap.IsVisible ? null : Compute(snap, panelWidth, panelHeight, centerPanel);
    }
}
