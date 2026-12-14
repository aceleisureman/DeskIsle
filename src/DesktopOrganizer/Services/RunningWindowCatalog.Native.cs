using System.Runtime.InteropServices;
using System.Text;
using DesktopOrganizer.Native;
using Microsoft.Win32.SafeHandles;

namespace DesktopOrganizer.Services;

internal sealed partial class RunningWindowCatalog
{
    private const uint GwOwner = 4;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int SwRestore = 9;
    private const int WmGetIcon = 0x007F;
    private const int WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;
    private const uint SmtoAbortIfHungOrExited = 0x0002 | 0x0020;
    private const ushort VtLpwstr = 31;

    private static string? ReadWindowAppId(IntPtr hwnd)
    {
        var iid = typeof(IWindowPropertyStore).GUID;
        IWindowPropertyStore? store = null;
        try
        {
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store is null) return null;
            var key = new PropertyKey
            {
                FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
                Id = 5, // System.AppUserModel.ID
            };
            var value = default(PropertyVariant);
            try
            {
                if (store.GetValue(ref key, ref value) != 0 || value.Type != VtLpwstr || value.Pointer == IntPtr.Zero)
                    return null;
                var id = Marshal.PtrToStringUni(value.Pointer);
                return string.IsNullOrWhiteSpace(id) ? null : id;
            }
            finally { PropVariantClear(ref value); }
        }
        catch (COMException) { return null; }
        finally { if (store is not null) Marshal.ReleaseComObject(store); }
    }

    private static IntPtr ReadWindowIcon(IntPtr hwnd, int size) =>
        SendMessageTimeout(hwnd, WmGetIcon, new IntPtr(size), IntPtr.Zero, SmtoAbortIfHungOrExited, 45, out var icon) != IntPtr.Zero
            ? icon : IntPtr.Zero;

    private static IntPtr ReadClassIcon(IntPtr hwnd, int index) => IntPtr.Size == 8
        ? GetClassLongPtr(hwnd, index)
        : new IntPtr(unchecked((int)GetClassLong(hwnd, index)));

    private static void NotifyOnTaskbar(IntPtr hwnd)
    {
        var data = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = hwnd, Flags = 2, Count = 2 };
        FlashWindowEx(ref data);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint Id;
    }

    // PROPVARIANT 的联合体需要能容纳 CA 数组，在 64 位进程中大小为 24 字节。
    [StructLayout(LayoutKind.Explicit)]
    private struct PropertyVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
        [FieldOffset(8)] public CountedArray Array;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CountedArray
    {
        public uint Count;
        public IntPtr Data;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWindowPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, ref PropertyVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IWindowPropertyStore? store);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropertyVariant value);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint mode);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder appId);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int capacity);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetLastActivePopup(IntPtr hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hwnd, int command);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW", ExactSpelling = true)]
    private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetClassLongW", ExactSpelling = true)]
    private static extern uint GetClassLong(IntPtr hwnd, int index);
}
