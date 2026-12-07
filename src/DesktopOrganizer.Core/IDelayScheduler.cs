namespace DesktopOrganizer.Core;

public interface IDelayScheduler
{
    /// <summary>取消同 key 的前一次延迟，并在 delayMs 后执行 action（若未被再次取消）。</summary>
    void Debounce(string key, int delayMs, Action action);

    void Cancel(string key);

    void CancelAll();
}
