using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public sealed class FakeDelayScheduler : IDelayScheduler
{
    private readonly Dictionary<string, (int Delay, Action Action)> _pending = new();

    public void Debounce(string key, int delayMs, Action action) => _pending[key] = (delayMs, action);

    public void Cancel(string key) => _pending.Remove(key);

    public void CancelAll() => _pending.Clear();

    public bool Has(string key) => _pending.ContainsKey(key);

    public void Flush(string key)
    {
        if (_pending.Remove(key, out var item))
        {
            item.Action();
        }
    }
}
