using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 从其他目录导入游戏。
///
/// 两种来源：已经装好的 .minecraft（含 versions 或 launcher_profiles.json），
/// 以及 Modrinth 整合包目录（含 modrinth.index.json）。
/// 两种落地方式：复制一份到本启动器目录，或者直接引用原位置——后者所有改动都写回原目录。
/// </summary>
public sealed class ImportGameDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly TextBox _path = new() { Watermark = "选择 .minecraft 或整合包目录", MinHeight = 34 };
    private readonly TextBlock _detect = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly RadioButton _copy = new() { Content = "复制一份到本启动器（多占一份空间）", IsChecked = false, FontSize = 12.5 };
    private readonly RadioButton _link = new() { Content = "共享（引用原位置，不复制文件）", IsChecked = true, FontSize = 12.5 };
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, IsVisible = false, Height = 5 };

    public bool Succeeded { get; private set; }

    public ImportGameDialog(AppServices app)
        : base("导入游戏目录", "把别的启动器装好的游戏接进来，不用重新下载一遍。", 520)
    {
        _app = app;

        var browse = new Button { Content = "浏览…", Classes = { "ghost" }, Padding = new Thickness(12, 7), Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            var dir = await FilePicker.PickFolderAsync(this, "选择游戏目录");
            if (string.IsNullOrWhiteSpace(dir)) return;
            _path.Text = dir;
            Detect(dir);
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(_path);
        Grid.SetColumn(browse, 1);
        row.Children.Add(browse);

        Body.Children.Add(row);
        Body.Children.Add(_detect);

        _copy.GroupName = "mode";
        _link.GroupName = "mode";
        Body.Children.Add(new StackPanel { Spacing = 6, Children = { _copy, _link } });
        Body.Children.Add(_bar);

        AddCancel("取消");
        AddFooter("开始导入", DoImportAsync, primary: true);

        _path.TextChanged += (_, _) => Detect(_path.Text);
        Opened += (_, _) =>
        {
            var guess = _app.Settings.GameDirs.FirstOrDefault(d => !string.Equals(d, _app.CurrentGameDir, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(guess))
            {
                _path.Text = guess;
                Detect(guess);
            }
        };
    }

    private string _kind = "";

    private void Detect(string? dir)
    {
        _kind = "";
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _detect.Text = "还没选目录。";
            return;
        }

        if (File.Exists(Path.Combine(dir, "modrinth.index.json")))
        {
            _kind = "modrinth";
            _detect.Text = "识别为 Modrinth 整合包，会按包里的清单装成新实例。";
            _copy.IsEnabled = true;
            _link.IsEnabled = false;
            _link.IsChecked = false;
            _copy.IsChecked = true;
            return;
        }

        var versions = Path.Combine(dir, "versions");
        if (Directory.Exists(versions))
        {
            var n = 0;
            try { n = Directory.GetDirectories(versions).Length; } catch { }
            _kind = "minecraft";
            _detect.Text = $"识别为 .minecraft 目录，里面有 {n} 个版本。" +
                           (Paths.CanWrite(dir) ? "" : "\n注意：这个目录当前不可写，只能用「引用」模式。");
            _link.IsEnabled = true;
            _copy.IsEnabled = Paths.CanWrite(dir);
            if (!_copy.IsEnabled)
            {
                _link.IsChecked = true;
                _copy.IsChecked = false;
            }
            return;
        }

        _detect.Text = "这个目录看起来既不是 .minecraft 也不是 Modrinth 整合包。";
    }

    private async Task DoImportAsync()
    {
        var dir = (_path.Text ?? "").Trim();
        if (!Directory.Exists(dir))
        {
            _detect.Text = "目录不存在。";
            return;
        }

        _bar.IsVisible = true;
        try
        {
            if (_kind == "modrinth")
            {
                _detect.Text = "正在打包整合包…";
                var temp = Path.Combine(Paths.CacheDir, "import-" + Guid.NewGuid().ToString("N")[..8] + ".mrpack");
                await Task.Run(() =>
                {
                    if (File.Exists(temp)) File.Delete(temp);
                    System.IO.Compression.ZipFile.CreateFromDirectory(dir, temp);
                });

                var result = await _app.Modpacks.InstallMrpackAsync(temp, m => Dispatcher.UIThread.Post(() => _detect.Text = m));
                Succeeded = result.Ok;
                _detect.Text = result.Ok ? $"已创建实例 {result.InstanceName}" : "导入失败：" + result.Message;
                try { File.Delete(temp); } catch { }
                if (Succeeded) { Close(); return; }
            }
            else if (_kind == "minecraft")
            {
                if (_link.IsChecked == true)
                {
                    if (!_app.Settings.GameDirs.Contains(dir)) _app.Settings.GameDirs.Add(dir);
                    _app.Settings.Save();
                    Succeeded = true;
                    Close();
                    return;
                }

                // 复制：只搬版本 / 模组 / 存档这些用户资产，缓存类不搬
                var target = Paths.PortableGameDir;
                FsGuard.EnsureOrThrow(target);
                foreach (var sub in new[] { "versions", "mods", "saves", "resourcepacks", "shaderpacks", "config", "schematics" })
                {
                    var src = Path.Combine(dir, sub);
                    if (!Directory.Exists(src)) continue;
                    _detect.Text = $"正在复制 {sub}…";
                    await Task.Run(() => CopyDir(src, Path.Combine(target, sub)));
                }
                if (!_app.Settings.GameDirs.Contains(target)) _app.Settings.GameDirs.Insert(0, target);
                _app.Settings.Save();
                Succeeded = true;
                Close();
            }
            else
            {
                _detect.Text = "先选一个能识别的目录。";
            }
        }
        catch (Exception ex)
        {
            _detect.Text = "导入失败：" + FsGuard.Explain(ex, dir);
            Log.Error("Import", ex.ToString());
        }
        finally
        {
            _bar.IsVisible = false;
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            try { File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), false); }
            catch { }
        }
        foreach (var sub in Directory.EnumerateDirectories(src))
        {
            try { CopyDir(sub, Path.Combine(dst, Path.GetFileName(sub))); }
            catch { }
        }
    }
}
