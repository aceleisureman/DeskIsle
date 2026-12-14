namespace DesktopOrganizer.Views;

/// <summary>Dock 的固定与置顶状态。</summary>
public partial class RunningDockWindow
{
    private bool _pinned = true;

    /// <summary>当前是否固定（置顶）。</summary>
    internal bool IsPinned => _pinned;

    /// <summary>由 App 在创建/读取设置后同步固定状态。</summary>
    internal void SetPinned(bool pinned)
    {
        _pinned = pinned;
        // 固定 = 始终置顶；取消固定后允许被其它窗口盖住。
        Topmost = pinned;
    }
}
