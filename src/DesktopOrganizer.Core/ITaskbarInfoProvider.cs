namespace DesktopOrganizer.Core;

public interface ITaskbarInfoProvider
{
    /// <summary>根据光标所在屏返回任务栏快照；失败返回 null。</summary>
    TaskbarSnapshot? TryGetSnapshot();
}
