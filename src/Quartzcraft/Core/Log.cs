using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Quartzcraft.Core;

/// <summary>简单滚动日志。多线程安全，界面订阅 OnLog 即可实时显示。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly List<LogEntry> Buffer = new();
    private static StreamWriter? _writer;
    private static string? _currentFile;
    private static Timer? _flushTimer;
    private const int MaxBuffer = 4000;

    public static event Action<LogEntry>? OnLog;

    public static string CurrentFile => _currentFile ?? "";

    public sealed record LogEntry(DateTime Time, LogLevel Level, string Category, string Message)
    {
        public string Text => $"[{Time:HH:mm:ss}] [{Level.ToString().ToUpperInvariant()}] [{Category}] {Message}";
    }

    public enum LogLevel { Debug, Info, Warn, Error }

    static Log()
    {
        string file;
        lock (Gate)
        {
            file = Path.Combine(Paths.LogsDir, $"quartzcraft-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            try
            {
                _writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8) { AutoFlush = true };
                _currentFile = file;
            }
            catch { }
        }
        CleanupOldLogs();
        _flushTimer = new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
    }

    private static void CleanupOldLogs()
    {
        try
        {
            var dir = Paths.LogsDir;
            if (!Directory.Exists(dir)) return;
            foreach (var f in new DirectoryInfo(dir).GetFiles("quartzcraft-*.log").OrderByDescending(x => x.LastWriteTime).Skip(30))
                f.Delete();
        }
        catch { }
    }

    public static void Debug(string category, string message) => Write(LogLevel.Debug, category, message);
    public static void Info(string category, string message) => Write(LogLevel.Info, category, message);
    public static void Warn(string category, string message) => Write(LogLevel.Warn, category, message);
    public static void Error(string category, string message) => Write(LogLevel.Error, category, message);
    public static void Error(string category, string message, Exception ex) => Write(LogLevel.Error, category, $"{message} :: {ex.GetType().Name}: {ex.Message}");

    public static void Write(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, category, message);
        lock (Gate)
        {
            Buffer.Add(entry);
            if (Buffer.Count > MaxBuffer) Buffer.RemoveRange(0, Buffer.Count - MaxBuffer);
            try { _writer?.WriteLine(entry.Text); } catch { }
        }
        try { OnLog?.Invoke(entry); } catch { }
    }

    public static IReadOnlyList<LogEntry> Snapshot()
    {
        lock (Gate) return Buffer.ToArray();
    }

    public static string SetupCrashHandler()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                Log.Error("Crash", "未处理异常\n" + ex);
            else
                Log.Error("Crash", "未处理异常：" + e.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Warn("Crash", $"未观察的任务异常：{e.Exception}");
            e.SetObserved();
        };
        // UI 线程异常若无人接管会静默杀掉进程，这里落盘完整堆栈方便定位
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Error("Crash", "UI 线程异常\n" + e.Exception);
        };
        return _currentFile ?? "";
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static T? Load<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        }
        catch (Exception ex)
        {
            Log.Warn("Json", $"读取 {Path.GetFileName(path)} 失败：{ex.Message}");
            return null;
        }
    }

    public static async Task<T?> LoadAsync<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            await using var fs = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(fs, Options);
        }
        catch (Exception ex)
        {
            Log.Warn("Json", $"读取 {Path.GetFileName(path)} 失败：{ex.Message}");
            return null;
        }
    }

    public static bool Save<T>(string path, T value)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
            File.Move(tmp, path, true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Json", $"写入 {Path.GetFileName(path)} 失败：{ex.Message}");
            return false;
        }
    }

    public static T? Deserialize<T>(string text) => JsonSerializer.Deserialize<T>(text, Options);
    public static string Serialize(object? value) => JsonSerializer.Serialize(value, Compact);
}

public static class Fmt
{
    public static string Size(long bytes)
    {
        if (bytes < 0) return "?";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{(long)v} {units[i]}" : $"{v:0.##} {units[i]}";
    }

    public static string Speed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "0 B/s";
        return Size((long)bytesPerSecond) + "/s";
    }

    /// <summary>下载量等大数字的紧凑写法：1.2 万 / 3.4 亿。</summary>
    public static string Count(long value)
    {
        if (value >= 100_000_000) return $"{value / 100_000_000.0:0.#} 亿";
        if (value >= 10_000) return $"{value / 10_000.0:0.#} 万";
        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static string TimeAgo(DateTime time)
    {
        var span = DateTime.Now - time;
        if (span.TotalSeconds < 0) return "刚刚";
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays} 天前";
        return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static string Duration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}
