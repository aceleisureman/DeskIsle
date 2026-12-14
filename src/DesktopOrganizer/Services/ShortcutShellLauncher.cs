using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DesktopOrganizer.Services;

internal static class ShortcutShellLauncher
{
    private static readonly TaskCompletionSource<Dispatcher?> Ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly CancellationTokenSource Stopping = new();
    private static int _busy;

    // 只有尚未调用 Shell 才返回 false；原生操作失败则抛出异常，调用方不能重试。
    internal static async Task<bool> TrySubmitAsync(string absoluteShortcutPath)
    {
        if (Stopping.IsCancellationRequested || !Path.IsPathFullyQualified(absoluteShortcutPath)
            || !absoluteShortcutPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;

        try
        {
            // 只有占用 _busy 的首个请求能创建线程，不让慢速的 Shell 扩展阻塞后续启动。
            if (!Ready.Task.IsCompleted)
            {
                try
                {
                    var thread = new Thread(RunDispatcher) { IsBackground = true, Name = "Shortcut shell" };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"无法创建快捷方式启动线程：{ex}");
                    Ready.TrySetResult(null);
                }
            }
            var dispatcher = await Ready.Task.ConfigureAwait(false);
            if (dispatcher is null || dispatcher.HasShutdownStarted || Stopping.IsCancellationRequested) return false;

            // Dispatcher 取消的是尚未执行的委托。已经开始的调用必须返回真实结果。
            var entered = false;
            try
            {
                await dispatcher.InvokeAsync(() =>
                {
                    entered = true;
                    OpenShortcut(absoluteShortcutPath);
                }, DispatcherPriority.Normal, Stopping.Token).Task.ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!entered) { return false; }
            catch (InvalidOperationException) when (!entered && dispatcher.HasShutdownStarted) { return false; }
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal static void Shutdown()
    {
        if (Stopping.IsCancellationRequested) return;
        Stopping.Cancel();
        // 初始化尚未完成时直接唤醒等待者；运行中的 Shell 调用不 Join、不强制终止。
        Ready.TrySetResult(null);
        if (Ready.Task.IsCompletedSuccessfully && Ready.Task.Result is { HasShutdownStarted: false } dispatcher)
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
    }

    private static void RunDispatcher()
    {
        Dispatcher? dispatcher = null;
        var initialized = false;
        try
        {
            const uint coinitApartmentThreaded = 0x2;
            Marshal.ThrowExceptionForHR(CoInitializeEx(0, coinitApartmentThreaded));
            initialized = true; // S_OK 和 S_FALSE 都要在同一线程 CoUninitialize。
            dispatcher = Dispatcher.CurrentDispatcher;
            if (Ready.TrySetResult(dispatcher)) Dispatcher.Run();
        }
        catch (Exception ex) { Debug.WriteLine($"快捷方式启动线程不可用：{ex}"); }
        finally
        {
            Stopping.Cancel();
            Ready.TrySetResult(null);
            try
            {
                if (dispatcher is { HasShutdownStarted: false }) dispatcher.InvokeShutdown();
            }
            finally { if (initialized) CoUninitialize(); }
        }
    }

    private static void OpenShortcut(string path)
    {
        const uint seeMaskAsyncOk = 0x00100000, seeMaskFlagNoUi = 0x00000400;
        var info = new ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = seeMaskAsyncOk | seeMaskFlagNoUi,
            Verb = "open", File = path, Show = 1, // SW_SHOWNORMAL
        };
        // 让系统解释原快捷方式的参数、工作目录与权限；异步扩展可以继续使用该 STA 的消息泵。
        if (!ShellExecuteExW(ref info))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != 0) throw new Win32Exception(error);
            throw new InvalidOperationException("Windows 未能打开快捷方式，未返回错误代码。");
        }
    }

    // SHELLEXECUTEINFOW：两个 DWORD，指针自然对齐，末尾为句柄联合与进程句柄。
    // x86 大小 60 字节，x64 / ARM64 大小 112 字节。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public uint Size, Mask;
        public nint Window;
        public string? Verb, File;
        public nint Parameters, Directory;
        public int Show;
        public nint Instance, IdList, ClassName, ClassKey;
        public uint HotKey;
        public nint IconOrMonitor, Process;
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
