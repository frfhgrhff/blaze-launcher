using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 跨平台的进程启动工具：用托管代码重定向标准输入输出，不依赖 xterm / conhost。
/// </summary>
public static class ProcessLauncher
{
    public sealed class RunningProcess
    {
        public Process Process { get; init; } = null!;
        public event Action<string>? OutputReceived;
        public event Action<int>? Exited;
        public bool IsRunning { get { try { return !Process.HasExited; } catch { return false; } } }

        internal void RaiseOutput(string line) => OutputReceived?.Invoke(line);
        internal void RaiseExit(int code) => Exited?.Invoke(code);

        public void Send(string line)
        {
            try
            {
                Process.StandardInput.WriteLine(line);
                Process.StandardInput.Flush();
            }
            catch (Exception ex) { Log.Warn("Proc", $"写入标准输入失败：{ex.Message}"); }
        }

        public void Kill()
        {
            try { if (!Process.HasExited) Process.Kill(true); } catch { }
        }
    }

    /// <summary>启动 Java 进程（游戏或服务端），统一以行回调输出内容。</summary>
    public static RunningProcess StartJava(string javaPath, IEnumerable<string> args, string workingDir, Action<string>? onOutput = null)
    {
        var psi = BuildJavaStartInfo(javaPath, args, workingDir);
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var rp = new RunningProcess { Process = proc };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { onOutput?.Invoke(e.Data); rp.RaiseOutput(e.Data); } };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { onOutput?.Invoke(e.Data); rp.RaiseOutput(e.Data); } };
        proc.Exited += (_, _) => rp.RaiseExit(SafeExitCode(proc));
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        Log.Info("Launch", $"已启动 PID={proc.Id}：{javaPath}");
        return rp;
    }

    public static ProcessStartInfo BuildJavaStartInfo(string exe, IEnumerable<string> args, string workingDir)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!psi.Environment.ContainsKey("LANG") || string.IsNullOrEmpty(psi.Environment["LANG"]))
            psi.Environment["LANG"] = "en_US.UTF-8";
        return psi;
    }

    private static int SafeExitCode(Process p) { try { return p.ExitCode; } catch { return -1; } }
}

/// <summary>图片工具：缩略图按目标宽度降采样，避免大量截图占满内存。</summary>
public static class ImageUtil
{
    /// <summary>
    /// 按「路径 + 宽度 + 修改时间 + 长度」缓存的位图。截图页来回复查时以前每次都重新解码，
    /// 一次 120 张 340px 位图能把内存顶到上百 MB。这里命中缓存直接复用；文件被改写后
    /// 时间戳变化自然失效。缓存满时整表丢弃（不 Dispose，避免还有控件正在引用导致崩溃），
    /// 交给 GC 释放。
    /// </summary>
    private static readonly Dictionary<string, (DateTime Stamp, long Length, Avalonia.Media.Imaging.Bitmap Bmp)> Cache = new();
    private static readonly object CacheGate = new();

    private static bool TryGet(string path, int width, out Avalonia.Media.Imaging.Bitmap? bmp)
    {
        bmp = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var key = path + "|" + width.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (CacheGate)
            {
                if (Cache.TryGetValue(key, out var hit)
                    && hit.Stamp == info.LastWriteTimeUtc && hit.Length == info.Length)
                {
                    bmp = hit.Bmp;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static void Store(string path, int width, Avalonia.Media.Imaging.Bitmap bmp)
    {
        try
        {
            var info = new FileInfo(path);
            var key = path + "|" + width.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (CacheGate)
            {
                if (Cache.Count > 300) Cache.Clear();
                Cache[key] = (info.LastWriteTimeUtc, info.Length, bmp);
            }
        }
        catch { }
    }

    public static Avalonia.Media.Imaging.Bitmap? LoadThumbnail(string path, int decodeWidth = 320)
    {
        if (TryGet(path, decodeWidth, out var cached)) return cached;
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var bmp = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(fs, decodeWidth, Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality);
            if (bmp is not null) Store(path, decodeWidth, bmp);
            return bmp;
        }
        catch { return null; }
    }

    public static Avalonia.Media.Imaging.Bitmap? Load(string path)
    {
        if (TryGet(path, 0, out var cached)) return cached;
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            // Bitmap 的所有权转给 Store 的缓存，由缓存统一持有到进程结束；
            // 这里不能 using，否则返回的是已释放对象（CA2000 属误报）。
#pragma warning disable CA2000
            var bmp = new Avalonia.Media.Imaging.Bitmap(fs);
#pragma warning restore CA2000
            Store(path, 0, bmp);
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>读 PNG 头获取宽高（不解码整张图）。</summary>
    public static (int Width, int Height)? ReadPngSize(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[24];
            if (fs.Read(buf, 0, 24) < 24) return null;
            int w = (buf[16] << 24) | (buf[17] << 16) | (buf[18] << 8) | buf[19];
            int h = (buf[20] << 24) | (buf[21] << 16) | (buf[22] << 8) | buf[23];
            return (w, h);
        }
        catch { return null; }
    }
}
