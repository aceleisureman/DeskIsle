using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopOrganizer.Services;

/// <summary>当前用户的系统应用目录；用真实 AppUserModelID 关联历史并启动打包应用。</summary>
internal static class SystemStartAppCatalog
{
    internal const string ShellPrefix = @"shell:AppsFolder\";
    internal sealed record StartApp(string Name, string AppId, string? TargetPath);
    internal sealed record Snapshot(IReadOnlyList<StartApp> Apps, IReadOnlyDictionary<string, string> ShortcutAppIds);

    internal static bool IsShellAppPath(string path) => path.StartsWith(ShellPrefix, StringComparison.OrdinalIgnoreCase)
        && path.Length > ShellPrefix.Length;

    internal static Snapshot Read(IEnumerable<string> shortcutPaths)
    {
        // Shell 自动化在专用 STA 中运行，不阻塞 WPF 的 UI 线程。
        var paths = shortcutPaths.ToArray();
        var empty = new Snapshot(Array.Empty<StartApp>(), new Dictionary<string, string>());
        var result = empty;
        var thread = new Thread(() => result = new Snapshot(ReadCore(), ReadShortcutAppIds(paths)))
            { IsBackground = true, Name = "Start app catalog" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread.Join(TimeSpan.FromSeconds(10)) ? result : empty;
    }

    private static IReadOnlyList<StartApp> ReadCore()
    {
        var result = new List<StartApp>();
        object? shell = null, folder = null, items = null;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null) return result;
            shell = Activator.CreateInstance(type);
            if (shell is null) return result;
            folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
            if (folder is null) return result;
            items = ((dynamic)folder).Items();
            for (var index = 0; index < (int)((dynamic)items).Count; index++)
            {
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(index);
                    var name = (string?)((dynamic)item).Name;
                    var id = ((dynamic)item).ExtendedProperty("System.AppUserModel.ID") as string;
                    if (string.IsNullOrWhiteSpace(id)) id = (string?)((dynamic)item).Path;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;
                    var target = ((dynamic)item).ExtendedProperty("System.Link.TargetParsingPath") as string;
                    result.Add(new StartApp(name, id, target));
                }
                catch (Exception ex) { Debug.WriteLine($"读取系统应用入口失败：{ex.Message}"); }
                finally { Release(item); }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"读取系统应用目录失败：{ex.Message}"); }
        finally { Release(items); Release(folder); Release(shell); }
        return result;
    }

    private static IReadOnlyDictionary<string, string> ReadShortcutAppIds(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null || (shell = Activator.CreateInstance(type)) is null) return result;
            foreach (var group in paths.GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                object? folder = null;
                try
                {
                    folder = ((dynamic)shell).NameSpace(group.Key);
                    if (folder is null) continue;
                    foreach (var path in group)
                    {
                        object? item = null;
                        try
                        {
                            item = ((dynamic)folder).ParseName(Path.GetFileName(path));
                            if (item is null) continue;
                            var id = ((dynamic)item).ExtendedProperty("System.AppUserModel.ID") as string;
                            if (!string.IsNullOrWhiteSpace(id)) result[path] = id;
                        }
                        catch (Exception ex) { Debug.WriteLine($"读取快捷方式应用标识失败：{ex.Message}"); }
                        finally { Release(item); }
                    }
                }
                catch (Exception ex) { Debug.WriteLine($"读取快捷方式目录失败：{ex.Message}"); }
                finally { Release(folder); }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"读取快捷方式应用标识失败：{ex.Message}"); }
        finally { Release(shell); }
        return result;
    }

    internal static ImageSource? GetIcon(string parsingName)
    {
        IShellItemImageFactory? factory = null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out factory) != 0
                || factory is null) return null;
            // 先请求大尺寸并允许 Shell 返回更大的资源，避免 16/32 像素图标
            // 被放大到 Dock 中后出现明显的锯齿和模糊。
            foreach (var size in new[] { 96, 64, 48, 32 })
            {
                // BIGGERSIZEOK | ICONONLY；不同应用包可能只提供特定尺寸的有效资源。
                var result = factory.GetImage(new NativeSize { Width = size, Height = size }, 0x5, out bitmap);
                try
                {
                    if (result != 0 || bitmap == IntPtr.Zero) continue;
                    var image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    image.Freeze();
                    if (AppIconPixels.Inspect(image).Visible) return image;
                }
                finally
                {
                    if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                    bitmap = IntPtr.Zero;
                }
            }
            return null;
        }
        catch (Exception ex) { Debug.WriteLine($"读取系统应用图标失败：{ex.Message}"); return null; }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            Release(factory);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Width; public int Height; }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string name, IntPtr bindContext,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
