using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 全自动版本升级（对应 G07）：安装目标版本 → 建新实例 → 迁移世界 / 资源包 / 光影 / 配置 → 生成迁移报告。
/// 模组默认随实例一起带走，但会在报告里标注需要人工确认的项。
/// </summary>
public sealed class UpgradeDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly McInstance _source;

    private readonly ComboBox _versionBox = new() { MinHeight = 34 };
    private readonly ComboBox _loaderBox = new() { MinHeight = 34 };
    private readonly TextBox _nameBox = new() { MinHeight = 34 };
    private readonly CheckBox _worlds = Check("迁移世界存档（saves）", true);
    private readonly CheckBox _packs = Check("迁移资源包与光影（resourcepacks / shaderpacks）", true);
    private readonly CheckBox _config = Check("迁移配置与按键设置（config / options.txt）", true);
    private readonly CheckBox _mods = Check("保留模组文件（不会自动换成目标版本）", true);
    private readonly TextBox _log = LogBox(130);
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 5, IsVisible = false };
    private readonly StackPanel _progress = new() { Spacing = 8, IsVisible = false };

    private readonly List<VersionManifest.VersionManifestEntry> _versions = new();
    private bool _busy;

    private static readonly string[] LoaderKeys = { "vanilla", "fabric", "quilt", "forge", "neoforge" };
    private static readonly string[] LoaderTitles = { "原版", "Fabric", "Quilt", "Forge", "NeoForge" };

    public UpgradeDialog(AppServices app, McInstance instance)
        : base("升级实例", $"{instance.DisplayName ?? instance.Name} · 安装一个新版本并迁移数据，原实例会保留。", 560)
    {
        _app = app;
        _source = instance;

        _loaderBox.ItemsSource = LoaderTitles.ToList();
        var current = LoaderKeys.ToList().FindIndex(k => instance.Loaders.Any(l => l.Contains(k, StringComparison.OrdinalIgnoreCase)));
        if (instance.Loaders.Count == 0) current = 0;
        _loaderBox.SelectedIndex = Math.Max(0, current);
        _loaderBox.SelectionChanged += (_, _) => UpdateName();

        _nameBox.Text = SuggestName();

        Body.Children.Add(Field("目标游戏版本", _versionBox, "只列出正式版。原版实例升级后仍是原版。"));
        Body.Children.Add(Field("加载器", _loaderBox, "升级到新版时通常需要同款加载器的新版本，安装器会自动取最新兼容版本。"));
        Body.Children.Add(Field("新实例名", _nameBox, "升级结果是一个独立实例，确认没问题后再删除旧实例。"));
        Body.Children.Add(SectionTitle("迁移内容"));
        Body.Children.Add(_worlds);
        Body.Children.Add(_packs);
        Body.Children.Add(_config);
        Body.Children.Add(_mods);
        Body.Children.Add(new TextBlock
        {
            Text = "模组不会自动替换成目标版本，升级后如果启动崩溃，请回到实例的「模组」页逐个禁用排查；迁移报告会列出所有需要确认的项。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });

        _progress.Children.Add(new TextBlock { Text = "升级日志", FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") });
        _progress.Children.Add(_bar);
        _progress.Children.Add(_log);
        Body.Children.Add(_progress);

        AddCancel();
        AddFooter("开始升级", RunAsync, primary: true);

        Opened += async (_, _) => await LoadVersionsAsync();
    }

    private string SuggestName()
    {
        if (_versionBox.SelectedItem is not string ver) ver = "";
        var baseName = _source.Name;
        var name = string.IsNullOrEmpty(ver) ? baseName + "-new" : $"{baseName}-{ver}";
        var i = 2;
        while (Directory.Exists(Path.Combine(_source.GameDir, "versions", name)))
            name = $"{baseName}-{ver}-{i++}";
        return name;
    }

    private void UpdateName()
    {
        if (string.IsNullOrWhiteSpace(_nameBox.Text) || _nameBox.Text == SuggestName())
            _nameBox.Text = SuggestName();
    }

    private async Task LoadVersionsAsync()
    {
        try
        {
            var manifest = await _app.Game.LoadManifestAsync(false);
            _versions.Clear();
            _versions.AddRange((manifest.Versions ?? new List<VersionManifest.VersionManifestEntry>())
                .Where(v => v.Type == "release")
                .OrderByDescending(v => v.ReleaseTime ?? DateTime.MinValue));
            _versionBox.ItemsSource = _versions.Select(v => v.Id).ToList();
            var newer = _versions.FirstOrDefault(v => string.CompareOrdinal(v.Id, _source.VersionId) > 0) ?? _versions.FirstOrDefault();
            if (newer is not null) _versionBox.SelectedItem = newer.Id;
            _versionBox.SelectionChanged += (_, _) => _nameBox.Text = SuggestName();
            _nameBox.Text = SuggestName();
        }
        catch (Exception ex)
        {
            SetStatus("读取版本清单失败：" + ex.Message);
        }
    }

    private async Task RunAsync()
    {
        if (_busy) return;
        if (_versionBox.SelectedItem is not string target)
        {
            SetStatus("请选择目标版本");
            return;
        }
        var name = (_nameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            SetStatus("实例名不合法");
            return;
        }
        if (Directory.Exists(Path.Combine(_source.GameDir, "versions", name)))
        {
            SetStatus("同名实例已存在");
            return;
        }

        _busy = true;
        _bar.IsVisible = true;
        _progress.IsVisible = true;
        _log.Text = "";
        var ct = CancellationToken.None;

        void Append(string line) => Dispatcher.UIThread.Post(() =>
        {
            _log.Text = string.IsNullOrEmpty(_log.Text) ? line : _log.Text + Environment.NewLine + line;
            _log.CaretIndex = _log.Text?.Length ?? 0;
        });

        try
        {
            var loaderIndex = _loaderBox.SelectedIndex <= 0 ? 0 : _loaderBox.SelectedIndex;
            var loader = LoaderKeys[Math.Max(0, loaderIndex)];
            Append($"目标：{target} · {LoaderTitles[loaderIndex]}");

            var request = new VersionInstaller.InstallRequest
            {
                GameDir = _source.GameDir,
                McVersion = target,
                Type = loader,
                LoaderVersion = "latest",
                CustomName = name,
            };
            var installedId = await Task.Run(() => _app.Installer.InstallAsync(request, Append, ct), ct);

            Append("安装完成，正在创建新实例…");
            if (!Directory.Exists(Path.Combine(_source.GameDir, "versions", name)))
                await _app.Instances.CreateAsync(_source.GameDir, name, installedId, name, ct);
            await _app.Instances.EnsureLayoutAsync(_source.GameDir, name, installedId, name, ct);
            await _app.Instances.ScanAsync(ct);
            var dest = _app.Instances.Find(_source.GameDir, name) ?? _app.Instances.Find(_source.GameDir, installedId);
            if (dest is null) throw new InvalidOperationException("新实例登记失败");

            var options = new UpgradeOptions
            {
                Worlds = _worlds.IsChecked == true,
                Packs = _packs.IsChecked == true,
                Config = _config.IsChecked == true,
                Mods = _mods.IsChecked == true,
            };
            var migrated = await Task.Run(() => InstanceUpgrader.Migrate(_source, dest, options), ct);
            foreach (var line in migrated.Lines) Append(line);
            Append($"共复制 {migrated.CopiedFiles} 个文件（失败 {migrated.FailedFiles} 个）");
            if (migrated.ReportPath.Length > 0) Append("已写入迁移报告：" + migrated.ReportPath);

            dest.DisplayName = name;
            _app.Game.SaveInstanceMetadata(dest);
            _app.Settings.SelectedInstance = dest.Name;
            _app.Settings.Save();

            Append("升级完成。");
            await Task.Delay(500);
            Close(true);
        }
        catch (Exception ex)
        {
            Append("升级失败：" + ex.Message);
            SetStatus("升级失败：" + ex.Message);
            Log.Error("Upgrade", ex.ToString());
            _busy = false;
            _bar.IsVisible = false;
        }
    }
}
