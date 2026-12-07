using System.Windows.Threading;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Services;

internal sealed class DispatcherDelayScheduler : IDelayScheduler
{
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, DispatcherTimer> _timers = new();

    public DispatcherDelayScheduler(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void Debounce(string key, int delayMs, Action action)
    {
        Cancel(key);
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(delayMs),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _timers.Remove(key);
            action();
        };
        _timers[key] = timer;
        timer.Start();
    }

    public void Cancel(string key)
    {
        if (_timers.Remove(key, out var timer))
        {
            timer.Stop();
        }
    }

    public void CancelAll()
    {
        foreach (var timer in _timers.Values)
        {
            timer.Stop();
        }

        _timers.Clear();
    }
}
