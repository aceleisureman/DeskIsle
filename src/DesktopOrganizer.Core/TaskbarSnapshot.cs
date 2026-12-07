namespace DesktopOrganizer.Core;

public enum TaskbarEdge { Left, Top, Right, Bottom }

/// <summary>任务栏所在显示器的布局，所有矩形均使用物理屏幕像素。</summary>
public sealed class TaskbarSnapshot
{
    public required ScreenRect Taskbar { get; init; }
    public required ScreenRect StartButton { get; init; }
    public required ScreenRect WorkArea { get; init; }
    public TaskbarEdge? Edge { get; init; }
    public double DpiScale { get; init; } = 1;
    public bool IsVisible { get; init; } = true;
    public string StartButtonSource { get; init; } = "estimated";

    public TaskbarEdge DockEdge => Edge ?? (Taskbar.Width >= Taskbar.Height
        ? Taskbar.CenterY < WorkArea.CenterY ? TaskbarEdge.Top : TaskbarEdge.Bottom
        : Taskbar.CenterX < WorkArea.CenterX ? TaskbarEdge.Left : TaskbarEdge.Right);
}
