using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public class TaskbarAnchorTests
{
    private static TaskbarSnapshot BottomBar() => new()
    {
        Taskbar = new ScreenRect(0, 1040, 1920, 1080),
        StartButton = new ScreenRect(900, 1044, 948, 1076),
        WorkArea = new ScreenRect(0, 0, 1920, 1040),
    };

    [Fact]
    public void Compute_PlacesPanelAboveTaskbar_NearFakeButton()
    {
        var result = new TaskbarAnchor().Compute(BottomBar());

        Assert.Equal(UiConstants.PanelWidth, result.Panel.Width);
        Assert.Equal(UiConstants.PanelHeight, result.Panel.Height);
        Assert.Equal(1040 - UiConstants.PanelTaskbarGap, result.Panel.Bottom);
        // 面板中心对齐仿造按钮中心
        Assert.Equal(result.HotZone.CenterX, result.Panel.CenterX);
    }

    [Fact]
    public void Compute_FakeButton_SitsLeftOfStart_InsideTaskbar()
    {
        var snap = BottomBar();
        var result = new TaskbarAnchor().Compute(snap);

        Assert.Equal(UiConstants.FakeButtonWidth, result.HotZone.Width);
        // 在开始左侧
        Assert.True(result.HotZone.Right <= snap.StartButton.Left);
        // 垂直落在任务栏内
        Assert.True(result.HotZone.Top >= snap.Taskbar.Top);
        Assert.True(result.HotZone.Bottom <= snap.Taskbar.Bottom);
    }

    [Fact]
    public void Compute_ClampsPanel_WhenWouldOverflowLeft()
    {
        var snap = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(0, 1040, 800, 1080),
            StartButton = new ScreenRect(40, 1044, 80, 1076),
            WorkArea = new ScreenRect(0, 0, 800, 1040),
        };
        var panel = new TaskbarAnchor().Compute(snap).Panel;
        Assert.Equal(UiConstants.PanelScreenMargin, panel.Left);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-2560, -1440)]
    public void Compute_TopTaskbar_PlacesCenteredPanelBelowBar(int screenLeft, int screenTop)
    {
        var snap = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(screenLeft, screenTop, screenLeft + 2560, screenTop + 48),
            StartButton = new ScreenRect(screenLeft + 900, screenTop, screenLeft + 948, screenTop + 48),
            WorkArea = new ScreenRect(screenLeft, screenTop + 48, screenLeft + 2560, screenTop + 1440),
        };

        var result = new TaskbarAnchor().Compute(snap, 1200, 900, centerPanel: true);

        Assert.Equal(snap.WorkArea.CenterX, result.Panel.CenterX);
        Assert.Equal(snap.WorkArea.Top + UiConstants.PanelScreenMargin, result.Panel.Top);
        Assert.True(result.Panel.Top >= snap.Taskbar.Bottom + UiConstants.PanelTaskbarGap);
        Assert.True(result.Panel.Bottom <= snap.WorkArea.Bottom);
    }

    [Fact]
    public void Compute_BottomTaskbar_CenteredPanelStaysAboveBar()
    {
        var snap = BottomBar();
        var result = new TaskbarAnchor().Compute(snap, 1200, 900, centerPanel: true);

        Assert.Equal(snap.WorkArea.CenterX, result.Panel.CenterX);
        Assert.Equal(snap.Taskbar.Top - Math.Max(UiConstants.PanelTaskbarGap, UiConstants.PanelScreenMargin),
            result.Panel.Bottom);
    }

    [Fact]
    public void Compute_TopTaskbarOverlappingWorkArea_DoesNotCoverBar()
    {
        var snap = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(0, 0, 1920, 48),
            StartButton = new ScreenRect(900, 0, 948, 48),
            WorkArea = new ScreenRect(0, 0, 1920, 1080),
        };

        var panel = new TaskbarAnchor().Compute(snap, 1000, 600, centerPanel: true).Panel;

        Assert.Equal(48 + Math.Max(UiConstants.PanelTaskbarGap, UiConstants.PanelScreenMargin), panel.Top);
    }

    [Fact]
    public void Compute_TaskbarMovesToTop_UpdatesPanelPosition()
    {
        var anchor = new TaskbarAnchor();
        var bottom = anchor.Compute(BottomBar(), 1000, 600, centerPanel: true);
        var top = anchor.Compute(new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(0, 0, 1920, 40),
            StartButton = new ScreenRect(900, 0, 948, 40),
            WorkArea = new ScreenRect(0, 40, 1920, 1080),
        }, 1000, 600, centerPanel: true);

        Assert.Equal(bottom.Panel.CenterX, top.Panel.CenterX);
        Assert.True(top.Panel.Top < bottom.Panel.Top);
        Assert.Equal(40 + UiConstants.PanelScreenMargin, top.Panel.Top);
    }
}
