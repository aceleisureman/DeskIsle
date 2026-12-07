namespace DesktopOrganizer.Core;

public sealed class PopupController
{
    private readonly IDelayScheduler _scheduler;
    private readonly Action _open;
    private readonly Action _close;
    private readonly Func<bool> _isAutoHideBlocked;
    private bool _pointerInHotZone;
    private bool _pointerInPanel;
    private bool _canResumeAutoHide;

    public bool IsOpen { get; private set; }

    public PopupController(
        IDelayScheduler scheduler,
        Action open,
        Action close,
        Func<bool>? isAutoHideBlocked = null)
    {
        _scheduler = scheduler;
        _open = open;
        _close = close;
        _isAutoHideBlocked = isAutoHideBlocked ?? (() => false);
    }

    public void OnHotZoneEnter()
    {
        _pointerInHotZone = true;
        _scheduler.Cancel("hide");
        if (!IsOpen)
        {
            _scheduler.Debounce("show", UiConstants.ShowDelayMs, OpenCore);
        }
    }

    public void OnHotZoneLeave()
    {
        _pointerInHotZone = false;
        ScheduleHideIfNeeded();
    }

    public void OnPanelEnter()
    {
        _pointerInPanel = true;
        _scheduler.Cancel("hide");
        // 只有鼠标离开引发的收起可以反向恢复，明确点击关闭/启动应用仍保持关闭。
        if (!IsOpen && _canResumeAutoHide) OpenCore();
    }

    public void OnPanelLeave()
    {
        _pointerInPanel = false;
        ScheduleHideIfNeeded();
    }

    public void Toggle()
    {
        if (IsOpen)
        {
            RequestCloseImmediate();
        }
        else
        {
            OpenCore();
        }
    }

    public void RequestCloseImmediate()
        => CloseCore(allowPointerResume: false);

    private void CloseCore(bool allowPointerResume)
    {
        _scheduler.CancelAll();
        _canResumeAutoHide = allowPointerResume;
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _close();
    }

    private void ScheduleHideIfNeeded()
    {
        if (_pointerInHotZone || _pointerInPanel)
        {
            return;
        }

        _scheduler.Cancel("show");
        if (IsOpen)
        {
            _scheduler.Debounce("hide", UiConstants.HideDelayMs, () =>
            {
                if (_pointerInHotZone || _pointerInPanel)
                {
                    return;
                }

                if (_isAutoHideBlocked())
                {
                    // 输入法/键入保护结束后仍需收起，不能只检查一次便永久停留。
                    ScheduleHideIfNeeded();
                    return;
                }

                CloseCore(allowPointerResume: true);
            });
        }
    }

    private void OpenCore()
    {
        _scheduler.Cancel("hide");
        if (IsOpen)
        {
            return;
        }

        IsOpen = true;
        _canResumeAutoHide = false;
        _open();
    }
}
