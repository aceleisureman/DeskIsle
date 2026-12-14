using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopOrganizer.Services;

internal static partial class Program
{
    /// <summary>
    /// 抓图诊断：把当前桌面上每个可见顶层窗口都抓一遍，落盘成 PNG 并打印元数据。
    /// 用来判断 PrintWindow 在这台机器的真实程序上到底能不能出图，而不是只看测试窗口。
    /// </summary>
    private static async Task VerifyThumbnailDiagnostics(string output)
    {
        Directory.CreateDirectory(output);
        var console = GetConsoleWindow();
        var found = new List<(string Title, IntPtr Handle, uint Pid)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || hwnd == console) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return true;
            var title = new StringBuilder(512);
            GetWindowText(hwnd, title, title.Capacity);
            if (title.Length == 0) return true;
            found.Add((title.ToString(), hwnd, pid));
            return true;
        }, IntPtr.Zero);

        var index = 0;
        var captured = 0;
        foreach (var window in found.Take(24))
        {
            var shot = await Task.Run(() => WindowThumbnailService.Capture(window.Handle));
            var name = $"{index++:00}.png";
            Console.WriteLine($"  {(shot.Bitmap is null ? "MISS" : "HIT ")}{(shot.IsStale ? "*" : " ")} {window.Title}");
            if (shot.Bitmap is null) continue;
            captured++;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(shot.Bitmap));
            await using var stream = File.Create(Path.Combine(output, name));
            encoder.Save(stream);
        }
        Check(captured > 0, $"Real desktop windows can be captured ({captured}/{Math.Min(24, found.Count)})");
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int capacity);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();
}
