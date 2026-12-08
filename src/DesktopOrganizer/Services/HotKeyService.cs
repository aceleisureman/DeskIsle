using System.Runtime.InteropServices;
using System.Windows.Interop;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Services;

/// <summary>
/// 全局热键服务：RegisterHotKey 注册 + 消息钩子转发。
/// Source（消息宿主 HWND）由 App 注入，通常是常驻窗口句柄。
/// </summary>
internal sealed class HotKeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private readonly int _firstHotKeyId;
    private int _hotKeyId;

    /// <summary>每个热键占用相邻的两个消息 ID，用于安全替换注册。</summary>
    public HotKeyService(int firstHotKeyId = 1)
    {
        _firstHotKeyId = firstHotKeyId;
        _hotKeyId = firstHotKeyId;
    }

    public HwndSource? Source { get; set; }
    public HotKeyCombo? Current { get; private set; }

    /// <summary>热键被按下（WM_HOTKEY 到达）。</summary>
    public event Action? HotKeyPressed;

    /// <summary>注册（或替换）当前热键。返回 null 表示成功，否则为错误消息。</summary>
    public string? Apply(HotKeyCombo combo)
    {
        if (Source is null)
        {
            return "窗口句柄未就绪";
        }

        if (Current?.Modifiers == combo.Modifiers && Current?.VirtualKey == combo.VirtualKey)
            return null;

        // 先用另一个 ID 注册，失败时原热键保持有效。
        var nextId = _hotKeyId == _firstHotKeyId ? _firstHotKeyId + 1 : _firstHotKeyId;
        if (!RegisterHotKey(Source.Handle, nextId, (uint)combo.Modifiers | MOD_NOREPEAT, (uint)combo.VirtualKey))
        {
            return Current is null ? "热键注册失败，可能已被其它程序占用。"
                : "新热键注册失败，原热键仍然有效。";
        }

        if (Current is not null && !UnregisterHotKey(Source.Handle, _hotKeyId))
        {
            UnregisterHotKey(Source.Handle, nextId);
            return "旧热键注销失败，已保留原热键。";
        }
        _hotKeyId = nextId;
        Current = combo;
        return null;
    }

    /// <summary>注销当前热键。幂等。</summary>
    public void Clear()
    {
        if (Source is not null && Current is not null)
        {
            UnregisterHotKey(Source.Handle, _hotKeyId);
        }

        Current = null;
    }

    /// <summary>WM_HOTKEY 钩子处理。挂到 <see cref="Source"/> 的 HwndSource.AddHook。</summary>
    public IntPtr HandleWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && Current is not null && wParam.ToInt32() == _hotKeyId)
        {
            handled = true;
            HotKeyPressed?.Invoke();
        }

        return IntPtr.Zero;
    }

    public void Dispose() => Clear();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
