namespace DesktopOrganizer.Core;

public static class UiConstants
{
    public const int PanelWidth = 960;
    public const int PanelHeight = 1000;

    /// <summary>仿造任务栏按钮宽度（接近 Win11 任务栏按钮）。</summary>
    public const int FakeButtonWidth = 44;

    /// <summary>与任务栏上下内边距后的最小高度；实际高度跟任务栏走。</summary>
    public const int FakeButtonMinHeight = 36;

    /// <summary>仿造按钮右缘与开始按钮左缘的间隙。</summary>
    public const int FakeButtonGapToStart = 6;

    public const int PanelScreenMargin = 8;
    public const int PanelTaskbarGap = 4;
    public const int ShowDelayMs = 120;
    public const int HideDelayMs = 320;
    public const int AnimationMs = 180;

    // 兼容旧测试名
    public const int HotZoneWidth = FakeButtonWidth;
    public const int HotZoneHeight = FakeButtonMinHeight;
}
