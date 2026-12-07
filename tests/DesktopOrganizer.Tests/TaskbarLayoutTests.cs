using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public class TaskbarLayoutTests
{
    [Theory]
    [InlineData(TaskbarEdge.Left, 1)]
    [InlineData(TaskbarEdge.Right, 1.25)]
    [InlineData(TaskbarEdge.Top, 1.5)]
    [InlineData(TaskbarEdge.Bottom, 2)]
    public void FourEdgesAndDpi_KeepPanelAndEntryInsideTheirAreas(TaskbarEdge edge, double scale)
    {
        var screen = new ScreenRect(-2560, -1440, 0, 0);
        var thickness = (int)(48 * scale);
        var bar = edge switch
        {
            TaskbarEdge.Left => screen with { Right = screen.Left + thickness },
            TaskbarEdge.Right => screen with { Left = screen.Right - thickness },
            TaskbarEdge.Top => screen with { Bottom = screen.Top + thickness },
            _ => screen with { Top = screen.Bottom - thickness }
        };
        var work = edge switch
        {
            TaskbarEdge.Left => screen with { Left = bar.Right },
            TaskbarEdge.Right => screen with { Right = bar.Left },
            TaskbarEdge.Top => screen with { Top = bar.Bottom },
            _ => screen with { Bottom = bar.Top }
        };
        var start = edge is TaskbarEdge.Top or TaskbarEdge.Bottom
            ? bar with { Left = -1400, Right = -1400 + thickness }
            : bar with { Top = -1100, Bottom = -1100 + thickness };
        var snap = new TaskbarSnapshot { Taskbar = bar, WorkArea = work, StartButton = start, Edge = edge, DpiScale = scale };
        var rects = new TaskbarAnchor().Compute(snap, 5000, 5000, centerPanel: true);
        AssertInside(rects.HotZone, bar);
        AssertInside(rects.Panel, work);
        Assert.True(rects.HotZone.Right <= start.Left || rects.HotZone.Left >= start.Right
            || rects.HotZone.Bottom <= start.Top || rects.HotZone.Top >= start.Bottom);
        switch (edge)
        {
            case TaskbarEdge.Left: Assert.True(rects.Panel.Left > bar.Right); break;
            case TaskbarEdge.Right: Assert.True(rects.Panel.Right < bar.Left); break;
            case TaskbarEdge.Top: Assert.True(rects.Panel.Top > bar.Bottom); break;
            case TaskbarEdge.Bottom: Assert.True(rects.Panel.Bottom < bar.Top); break;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    [InlineData(3)]
    public void ButtonSizeAndGap_ScaleWithTargetMonitor(double scale)
    {
        var snap = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(0, 2000, 4000, 2000 + (int)(48 * scale)),
            StartButton = new ScreenRect(1800, 2000, 1800 + (int)(48 * scale), 2000 + (int)(48 * scale)),
            WorkArea = new ScreenRect(0, 0, 4000, 2000), DpiScale = scale
        };
        var hot = new TaskbarAnchor().Compute(snap).HotZone;
        Assert.Equal((int)Math.Round(44 * scale), hot.Width);
        Assert.Equal((int)Math.Round(36 * scale), hot.Height);
        Assert.Equal((int)Math.Round(6 * scale), snap.StartButton.Left - hot.Right);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 2)]
    [InlineData(320, 6)]
    [InlineData(800, 24)]
    public void TinyTaskbarAndWorkArea_AlwaysReturnPositiveContainedRectangles(int width, int height)
    {
        var bar = new ScreenRect(-width, 0, 0, height);
        var work = new ScreenRect(-width, -100, 0, 0);
        var result = new TaskbarAnchor().Compute(new TaskbarSnapshot
        {
            Taskbar = bar, StartButton = bar with { Right = bar.Left + 1 }, WorkArea = work, Edge = TaskbarEdge.Bottom
        });
        AssertInside(result.HotZone, bar);
        AssertInside(result.Panel, work);
    }

    [Fact]
    public void LeftAlignedStart_PlacesEntryAfterStartInsteadOfCoveringIt()
    {
        var result = new TaskbarAnchor().Compute(new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(0, 1040, 1920, 1080),
            StartButton = new ScreenRect(0, 1040, 48, 1080), WorkArea = new ScreenRect(0, 0, 1920, 1040)
        });
        Assert.True(result.HotZone.Left >= 48 + UiConstants.FakeButtonGapToStart);
    }

    private static void AssertInside(ScreenRect inner, ScreenRect outer)
    {
        Assert.True(inner.Width > 0 && inner.Height > 0);
        Assert.True(inner.Left >= outer.Left && inner.Top >= outer.Top && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom);
    }
}
