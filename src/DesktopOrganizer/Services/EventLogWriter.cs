using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DesktopOrganizer.Services;

/// <summary>
/// 一条事件时间线日志。写到项目根目录（源码树里有 .sln 时）或程序目录下，
/// 每个实例独占一个文件名，满 2MB 自动滚成 <c>.1</c>，不会无限长。
///
/// 行格式是 TSV，直接拖进 Excel 就能按 ms 列排序找瓶颈：
/// <code>
/// ts                      seq  tid  event           ms     detail
/// 2026-12-13 16:02:57.123 412  1    panel.switch    18.442 from=PCB to=STM32
/// </code>
///
/// 写盘在后台线程，UI 线程只做一次入队，不会因为磁盘慢卡住界面。
/// </summary>
internal sealed class EventLogWriter
{
    private const long MaxBytes = 2L * 1024 * 1024;
    private const int FlushIntervalMs = 250;

    private readonly object _gate = new();
    private readonly Queue<string> _pending = new();
    private readonly StringBuilder _buffer = new(4096);
    private readonly string _fileName;

    private Thread? _worker;
    private AutoResetEvent? _wake;
    private StreamWriter? _writer;
    private string? _path;
    private long _written;
    private int _sequence;
    private volatile bool _shutdown;

    public EventLogWriter(string fileName) => _fileName = fileName;

    /// <summary>日志落盘位置；解析失败时为 null（此时静默丢弃，不影响功能）。</summary>
    public string? Path => _path;

    /// <summary>日志目录（项目根或程序目录）。</summary>
    public string? Directory { get; private set; }

    /// <summary>是否启用。默认启用，设置同名环境变量为 0 关掉。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>记录一条带耗时的关键事件。</summary>
    public void Event(string name, double milliseconds, string detail = "")
    {
        if (!Enabled) return;
        Write(DateTime.Now, name, milliseconds.ToString("0.000", CultureInfo.InvariantCulture), detail);
    }

    /// <summary>记录一条不带耗时的事件（启动、停止、状态这类）。</summary>
    public void Mark(string name, string detail = "")
    {
        if (!Enabled) return;
        Write(DateTime.Now, name, "-", detail);
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_writer is null) return;
            DrainLocked();
            TryFlushLocked();
        }
    }

    public void Shutdown()
    {
        _shutdown = true;
        _wake?.Set();
        _worker?.Join(500);
        lock (_gate)
        {
            DrainLocked();
            try { _writer?.Dispose(); }
            catch (IOException) { }
            _writer = null;
        }
    }

    private void Write(DateTime stamp, string name, string milliseconds, string detail)
    {
        var tid = Environment.CurrentManagedThreadId;
        var sequence = Interlocked.Increment(ref _sequence);
        var line = string.Format(CultureInfo.InvariantCulture,
            "{0:yyyy-MM-dd HH:mm:ss.fff}\t{1}\t{2}\t{3}\t{4}\t{5}",
            stamp, sequence, tid, name, milliseconds, detail);

        lock (_gate)
        {
            EnsureWorkerLocked();
            _pending.Enqueue(line);
        }
        _wake?.Set();
    }

    private void EnsureWorkerLocked()
    {
        if (_worker is not null) return;
        if (!TryOpenLocked())
        {
            Enabled = false;
            return;
        }

        _wake = new AutoResetEvent(false);
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = _fileName + "-log" };
        _worker.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
    }

    private bool TryOpenLocked()
    {
        foreach (var candidate in CandidateDirectories())
        {
            try
            {
                System.IO.Directory.CreateDirectory(candidate);
                var path = System.IO.Path.Combine(candidate, _fileName + ".log");
                var writer = new StreamWriter(
                    new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    new UTF8Encoding(false)) { AutoFlush = false };
                _writer = writer;
                _path = path;
                Directory = candidate;
                _written = new FileInfo(path).Length;
                if (_written == 0)
                {
                    writer.WriteLine("ts\tseq\ttid\tevent\tms\tdetail");
                    writer.Flush();
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 换下一个候选目录。
            }
        }
        return false;
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        var root = FindProjectRoot();
        if (root is not null) yield return root;
        yield return AppContext.BaseDirectory;
        yield return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopOrganizer");
    }

    /// <summary>从程序目录往上找第一个含 .sln 的目录；发布版没有 .sln，返回 null。</summary>
    private static string? FindProjectRoot()
    {
        try
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 10 && directory is not null; depth++)
            {
                if (directory.GetFiles("*.sln").Length > 0) return directory.FullName;
                directory = directory.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录不可读就当找不到。
        }
        return null;
    }

    private void WorkerLoop()
    {
        while (!_shutdown)
        {
            _wake?.WaitOne(FlushIntervalMs);
            lock (_gate)
            {
                if (_writer is null) break;
                DrainLocked();
                TryFlushLocked();
            }
        }
    }

    private void TryFlushLocked()
    {
        try { _writer?.Flush(); }
        catch (IOException) { }
    }

    private void DrainLocked()
    {
        if (_writer is null || _pending.Count == 0) return;

        _buffer.Clear();
        while (_pending.Count > 0) _buffer.Append(_pending.Dequeue()).Append('\n');

        try
        {
            _writer.Write(_buffer);
            _written += _buffer.Length;
            if (_written >= MaxBytes) RotateLocked();
        }
        catch (IOException)
        {
            // 写失败就丢掉这一批，避免无限堆积。
        }
    }

    private void RotateLocked()
    {
        if (_path is null) return;
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
            File.Move(_path, _path + ".1", overwrite: true);
            _writer = new StreamWriter(
                new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false)) { AutoFlush = false };
            const string header = "ts\tseq\ttid\tevent\tms\tdetail\n";
            _writer.WriteLine(header.TrimEnd('\n'));
            _written = _writer.Encoding.GetByteCount(header);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _written = 0;
        }
    }
}

/// <summary>托盘监控的事件时间线（<c>tray-events.log</c>）。</summary>
internal static class TrayEventLog
{
    private static readonly EventLogWriter Writer = new("tray-events");
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static string? Path => Writer.Path;

    public static bool Enabled
    {
        get => Writer.Enabled;
        set => Writer.Enabled = value;
    }

    public static void Event(string name, double milliseconds, string detail = "")
        => Writer.Event(name, milliseconds, detail);

    public static void Mark(string name, string detail = "") => Writer.Mark(name, detail);

    public static long Stamp() => Clock.ElapsedTicks;

    public static double Elapsed(long stamp)
        => (Clock.ElapsedTicks - stamp) * 1000.0 / Stopwatch.Frequency;

    public static void Flush() => Writer.Flush();
}

/// <summary>主面板交互的事件时间线（<c>panel-events.log</c>）：目录切换、列表整理、图标加载。</summary>
internal static class PanelEventLog
{
    private static readonly EventLogWriter Writer = new("panel-events");
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static string? Path => Writer.Path;

    public static bool Enabled
    {
        get => Writer.Enabled;
        set => Writer.Enabled = value;
    }

    public static void Event(string name, double milliseconds, string detail = "")
        => Writer.Event(name, milliseconds, detail);

    public static void Mark(string name, string detail = "") => Writer.Mark(name, detail);

    public static long Stamp() => Clock.ElapsedTicks;

    public static double Elapsed(long stamp)
        => (Clock.ElapsedTicks - stamp) * 1000.0 / Stopwatch.Frequency;

    public static void Flush() => Writer.Flush();
}
