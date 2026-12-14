using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DesktopOrganizer.Services;

internal sealed record WeatherLocationFix(double Latitude, double Longitude, double AccuracyMeters, DateTimeOffset Timestamp);

internal enum WeatherLocationFailure { AccessDenied, Unavailable, TimedOut, TooCoarse, Stale }

internal sealed class WeatherLocationException(WeatherLocationFailure reason, string message) : Exception(message)
{
    public WeatherLocationFailure Reason { get; } = reason;
}

internal static class WeatherLocationService
{
    internal const double MaxAccuracyMeters = 3000;
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan FixTimeout = TimeSpan.FromSeconds(15);

    // RequestAccessAsync 必须从前台应用的 UI 线程发起；只在用户选择系统定位后调用。
    internal static Task<WeatherLocationFix> GetCurrentAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<WeatherLocationFix>(token);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return Task.FromException<WeatherLocationFix>(Unavailable());
        return dispatcher.InvokeAsync(() => ReadAsync(token), DispatcherPriority.Normal, token).Task.Unwrap();
    }

    private static async Task<WeatherLocationFix> ReadAsync(CancellationToken caller)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); // 包括用户响应 Windows 权限提示的时间。
        var token = deadline.Token;
        // WPF 的 UI 线程本来就是 STA，RoInitialize 会返回 S_FALSE（已经初始化）。
        // 这种情况不能调 RoUninitialize：那会把 WPF 自己那份初始化一起减掉。
        var hr = RoInitialize(0); // RO_INIT_SINGLETHREADED；后续 await 保留 WPF Dispatcher 上下文。
        Check(hr);
        var owned = hr == 0;
        try
        {
            const string name = "Windows.Devices.Geolocation.Geolocator";
            Check(WindowsCreateString(name, (uint)name.Length, out var className));
            try
            {
                var staticsId = new Guid("9a8e7571-2df5-4591-9f87-eb5fd894e9b7");
                Check(RoGetActivationFactory(className, in staticsId, out var factoryPtr));
                using var factory = new ComRef(factoryPtr);
                using (var permission = factory.ReadObject(6)) // IGeolocatorStatics.RequestAccessAsync
                {
                    await WaitForAsync(permission, token);
                    var access = permission.ReadInt(8); // IAsyncOperation<GeolocationAccessStatus>.GetResults
                    if (access == 2) throw Denied();
                    if (access != 1) throw Unavailable();
                }

                token.ThrowIfCancellationRequested();
                Check(RoActivateInstance(className, out var instancePtr));
                using var instance = new ComRef(instancePtr);
                using var locator = instance.Query(new("a9c3bf62-4524-4989-8aa9-de019d2e551f"));
                Check(locator.Method<SetInt>(7)(locator.Value, 1)); // IGeolocator.DesiredAccuracy = High
                if (locator.ReadInt(12) is 3 or 5) throw Unavailable(); // Disabled / NotAvailable
                Check(locator.Method<RequestFix>(14)(locator.Value, MaxAge.Ticks, FixTimeout.Ticks, out var opPtr));
                using var operation = new ComRef(opPtr);
                await WaitForAsync(operation, token);
                using var position = operation.ReadObject(8); // IAsyncOperation<Geoposition>.GetResults
                using var coordinate = position.ReadObject(6); // IGeoposition.Coordinate
                return ReadFix(coordinate);
            }
            finally { WindowsDeleteString(className); }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw TimedOut();
        }
        finally { if (owned) RoUninitialize(); }
    }

    private static async Task WaitForAsync(ComRef operation, CancellationToken token)
    {
        using var info = operation.Query(new("00000036-0000-0000-C000-000000000046")); // IAsyncInfo
        try
        {
            // 首次快速探测，随后退避：等待定位的整个过程都跑在 WPF 的 Dispatcher 上，
            // 每 150ms 醒一次等于把 UI 线程的唤醒次数翻倍，退避到 600ms 足够跟手。
            var poll = 120;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                switch (info.ReadInt(7)) // Status
                {
                    case 0: await Task.Delay(poll, token); poll = Math.Min(600, poll + 120); break;
                    case 1: return;
                    case 2: throw Unavailable(); // 由系统取消，调用方取消则保留其 token。
                    case 3: Check(info.ReadInt(8)); throw Unavailable();
                    default: throw Unavailable();
                }
            }
        }
        catch (OperationCanceledException)
        {
            _ = info.Method<NoArgs>(9)(info.Value); // IAsyncInfo.Cancel；不继续后台跟踪。
            throw;
        }
    }

    private static WeatherLocationFix ReadFix(ComRef coordinate)
    {
        using var source = coordinate.Query(new("95e634be-dbd6-40ac-b8f2-a65c0340d9a6"));
        // SDK 的 Unknown(4) 是合法来源，仍须满足精度和时效要求；未识别的新枚举值不按精确定位处理。
        if (source.ReadInt(6) is not (0 or 1 or 2 or 4)) // Cellular / Satellite / WiFi / Unknown
            throw new WeatherLocationException(WeatherLocationFailure.TooCoarse,
                "Windows 只返回了大致位置或系统默认位置，请重试或手动选择地点。");
        Check(coordinate.Method<GetDouble>(9)(coordinate.Value, out var radius)); // Accuracy，单位米
        if (!double.IsFinite(radius) || radius <= 0 || radius > MaxAccuracyMeters)
            throw new WeatherLocationException(WeatherLocationFailure.TooCoarse,
                "Windows 未提供误差半径在 3 公里以内的定位，请重试或手动选择地点。");

        Check(coordinate.Method<GetLong>(13)(coordinate.Value, out var fileTime)); // UTC, 自 1601 年的 100ns 单位
        DateTimeOffset stamp;
        try { stamp = DateTimeOffset.FromFileTime(fileTime).ToUniversalTime(); }
        catch (ArgumentOutOfRangeException) { throw Stale(); }
        var age = DateTimeOffset.UtcNow - stamp;
        if (age > MaxAge || age < TimeSpan.FromMinutes(-1)) throw Stale();

        using var withPoint = coordinate.Query(new("feea0525-d22c-4d46-b527-0b96066fc7db"));
        using var point = withPoint.ReadObject(6); // IGeocoordinateWithPoint.Point
        Check(point.Method<GetPosition>(6)(point.Value, out var fix)); // IGeopoint.Position, WGS84
        if (!double.IsFinite(fix.Latitude) || !double.IsFinite(fix.Longitude)
            || fix.Latitude is < -90 or > 90 || fix.Longitude is < -180 or > 180)
            throw Unavailable();
        return new(fix.Latitude, fix.Longitude, radius, stamp);
    }

    private static WeatherLocationException Denied() => new(WeatherLocationFailure.AccessDenied,
        "Windows 未允许访问位置。可在系统的“位置”设置中允许桌面应用访问，或手动选择地点。");
    private static WeatherLocationException Unavailable() => new(WeatherLocationFailure.Unavailable,
        "Windows 定位服务不可用或暂时没有位置数据，可重试或手动选择地点。");
    private static WeatherLocationException Stale() => new(WeatherLocationFailure.Stale,
        "Windows 返回的位置已过期或时间异常，请重试或手动选择地点。");
    private static WeatherLocationException TimedOut() => new(WeatherLocationFailure.TimedOut,
        "等待 Windows 定位超时，请重试或手动选择地点。");
    private static void Check(int hr)
    {
        if (hr >= 0) return;
        throw (uint)hr switch
        {
            0x80070005 or 0x800704EC => Denied(), // E_ACCESSDENIED / ERROR_ACCESS_DISABLED_BY_POLICY
            0x800705B4 or 0x80070102 => TimedOut(), // ERROR_TIMEOUT / WAIT_TIMEOUT
            _ => Unavailable()
        };
    }

    // 项目的 net8.0-windows 未引用 WinRT 投影包。此处仅使用 SDK 发布的二进制接口；
    // windows.devices.geolocation.h / asyncinfo.h：IUnknown + IInspectable 占前 6 个槽。
    private sealed class ComRef(nint value) : IDisposable
    {
        internal nint Value { get; private set; } = value != 0 ? value : throw Unavailable();
        internal T Method<T>(int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(Value), slot * nint.Size));
        internal ComRef Query(Guid iid)
        {
            Check(Marshal.QueryInterface(Value, ref iid, out var result));
            return new(result);
        }
        internal ComRef ReadObject(int slot)
        {
            Check(Method<GetPtr>(slot)(Value, out var result));
            return new(result);
        }
        internal int ReadInt(int slot)
        {
            Check(Method<GetInt>(slot)(Value, out var result));
            return result;
        }
        public void Dispose()
        {
            if (Value == 0) return;
            Marshal.Release(Value);
            Value = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GeoPoint { public double Latitude, Longitude, Altitude; }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int NoArgs(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInt(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetInt(nint self, int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetLong(nint self, out long value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDouble(nint self, out double value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPtr(nint self, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPosition(nint self, out GeoPoint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int RequestFix(nint self, long maxAge, long timeout, out nint value);

    [DllImport("combase.dll", ExactSpelling = true)] private static extern int RoInitialize(int type);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern void RoUninitialize();
    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, uint length, out nint value);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint value);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int RoActivateInstance(nint name, out nint value);
}
