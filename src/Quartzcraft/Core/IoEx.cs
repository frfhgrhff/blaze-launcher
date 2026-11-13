using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Quartzcraft.Core;

public static class IoEx
{
    public static async Task SafeWriteAllTextAsync(string path, string content, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        await SafeWriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
    }

    public static void SafeWriteAllText(string path, string content) =>
        SafeWriteAllTextAsync(path, content).GetAwaiter().GetResult();

    public static async Task SafeWriteAllBytesAsync(string path, byte[] bytes, CancellationToken ct = default)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                await Task.Delay(120 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
        throw last ?? new IOException($"无法写入 {path}");
    }

    public static void SafeWriteAllBytes(string path, byte[] bytes) =>
        SafeWriteAllBytesAsync(path, bytes).GetAwaiter().GetResult();

    /// <summary>把文件/目录移动到系统回收站；各平台失败时降级为直接删除。</summary>
    public static bool MoveToRecycleBin(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(path))
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else if (Directory.Exists(path))
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else return false;
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                var trash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
                Directory.CreateDirectory(trash);
                var dest = UniquePath(Path.Combine(trash, Path.GetFileName(path)));
                if (Directory.Exists(path)) Directory.Move(path, dest);
                else File.Move(path, dest);
                return true;
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var filesTrash = Path.Combine(home, ".local", "share", "Trash", "files");
            var infoTrash = Path.Combine(home, ".local", "share", "Trash", "info");
            Directory.CreateDirectory(filesTrash);
            Directory.CreateDirectory(infoTrash);
            var destLinux = UniquePath(Path.Combine(filesTrash, Path.GetFileName(path)));
            if (Directory.Exists(path)) Directory.Move(path, destLinux);
            else File.Move(path, destLinux);
            File.WriteAllText(Path.Combine(infoTrash, Path.GetFileName(destLinux) + ".trashinfo"),
                $"[Trash Info]\nPath={path.Replace("\\", "/")}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Io", $"送入回收站失败，改为直接删除：{ex.Message}");
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
                return true;
            }
            catch (Exception ex2)
            {
                Log.Error("Io", $"删除失败 {path}：{ex2.Message}");
                return false;
            }
        }
    }

    public static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    public static string BackupFile(string path, string suffix = ".bak")
    {
        try
        {
            if (!File.Exists(path)) return "";
            var backup = path + suffix;
            File.Copy(path, backup, true);
            return backup;
        }
        catch (Exception ex)
        {
            Log.Warn("Io", $"备份失败 {path}：{ex.Message}");
            return "";
        }
    }
}
