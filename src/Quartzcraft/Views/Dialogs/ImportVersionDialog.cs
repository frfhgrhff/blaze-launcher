using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 导入外部版本（借鉴 PCL2 的「从文件夹导入」与 HMCL 的「导入版本」）：
/// 第一步选择文件夹——可以是某个 .minecraft（列出其中的 versions）、一个 versions 目录、或具体版本文件夹；
/// 第二步点「导入」后出现两个选择框：复制到本启动器目录 / 引用原位置（一切修改都在原位置进行）。
/// </summary>
public sealed class ImportVersionDialog : DialogBase
{
    private readonly AppServices _app;

    // ---- 第一步：选文件夹 ----
    private readonly TextBlock _pathText = new()
    {
        FontSize = 12,
        Foreground = Ui.Res("TextSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18.6,   // 中文长句需要更宽松的行高
        Text = "尚未选择文件夹",
    };
    private readonly StackPanel _versionList = new() { Spacing = 6 };
    private readonly ScrollViewer _listScroll = new() { MaxHeight = 260 };
    private readonly TextBlock _status = new()
    {
        FontSize = 12,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18.6,   // 中文长句需要更宽松的行高
    };

    // ---- 第二步：导入方式 ----
    private readonly StackPanel _modePanel = new() { Spacing = 10, IsVisible = false };
    private readonly ComboBox _targetDirBox = new() { MinHeight = 34 };
    private readonly TextBlock _modeSummary = new()
    {
        FontSize = 12,
        Foreground = Ui.Res("TextSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18.6,   // 中文长句需要更宽松的行高
    };

    private readonly TextBox _log = LogBox(120);
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 5, IsVisible = false };

    private Button? _backButton;
    private Button? _importButton;
    private bool _busy;

    // ---- 整合包（Modrinth .mrpack）模式 ----
    /// <summary>非空 = 正在导入一个 .mrpack 整合包（而非版本文件夹）。</summary>
    private string? _packPath;
    private Button _copyCard = null!;
    private Control _copyTitle = null!;
    private Button _refCard = null!;
    private Control _refTitle = null!;
    private Control _refHint = null!;
    private Button _packCard = null!;

    /// <summary>识别出的 versions 目录（候选版本文件夹的父目录）。</summary>
    private string _versionsRoot = "";
    /// <summary>候选版本文件夹的完整路径（预览阶段算好的信息）。</summary>
    private readonly List<McInstance> _candidates = new();
    private readonly Dictionary<string, CheckBox> _checks = new();

    public McInstance? FirstImported { get; private set; }

    public ImportVersionDialog(AppServices app)
        : base("导入版本", "支持两种格式：.minecraft（Versions 目录 / 版本文件夹）与 Modrinth（.mrpack 整合包 / 实例文件夹）。", 620)
    {
        _app = app;

        var pickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var browse = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { Ui.Icon(Ico.Folder, 14, "TextPrimaryBrush"), new TextBlock { Text = "选择文件夹…", FontSize = 12.5 } },
            },
            Classes = { "primary" },
            Padding = new Thickness(13, 8),
        };
        browse.Click += async (_, _) => await PickFolderAsync();
        pickRow.Children.Add(browse);

        var pickPack = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { Ui.Icon(Ico.Package, 14, "TextPrimaryBrush"), new TextBlock { Text = "选择 .mrpack 整合包…", FontSize = 12.5 } },
            },
            Padding = new Thickness(13, 8),
        };
        pickPack.Click += async (_, _) => await PickPackAsync();
        pickRow.Children.Add(pickPack);

        Body.Children.Add(pickRow);
        Body.Children.Add(_pathText);
        Body.Children.Add(_listScroll);
        _listScroll.Content = _versionList;
        Body.Children.Add(_status);

        // ---- 第二步 UI（先隐藏）----
        _modePanel.Children.Add(_modeSummary);
        _refTitle = SectionTitle("共享（推荐）");
        _modePanel.Children.Add(_refTitle);
        _refCard = BuildModeCard(
            Ico.Link,
            "共享这份版本，不复制文件",
            "启动器直接使用原位置的这一份版本，不额外占用空间；存档、模组、配置也都留在原位置，其他启动器可以继续用同一份。",
            isPrimary: true);
        _refCard.Click += async (_, _) => await RunImportAsync(copy: false);
        _modePanel.Children.Add(_refCard);
        _refHint = new TextBlock
        {
            Text = "删除共享实例只会移除引用，原位置的文件一个都不会动。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
        };
        _modePanel.Children.Add(_refHint);

        _copyTitle = SectionTitle("或者复制一份");
        _modePanel.Children.Add(_copyTitle);
        _copyCard = BuildModeCard(
            Ico.Library,
            "复制为独立副本",
            "把版本文件夹（含它继承的父版本）复制到下面选定的游戏目录，会多占一份空间，但和原位置互不影响。",
            isPrimary: false);
        _copyCard.Click += async (_, _) => await RunImportAsync(copy: true);
        _modePanel.Children.Add(_copyCard);
        _modePanel.Children.Add(Field("复制到哪个游戏目录", _targetDirBox, "版本会放进该目录的 versions 文件夹下。"));
        foreach (var dir in _app.Settings.GameDirs) _targetDirBox.Items.Add(dir);
        if (_targetDirBox.ItemCount > 0) _targetDirBox.SelectedIndex = 0;

        // 整合包专用安装卡片（只有选了 .mrpack 才显示）
        _packCard = BuildModeCard(
            Ico.Package,
            "安装整合包到上面选定的游戏目录",
            "自动安装对应加载器的游戏本体 → 建一个隔离实例 → 下载包内声明的模组/资源 → 铺开自带配置（overrides）。模组较多时需要几分钟。",
            isPrimary: true);
        _packCard.Click += async (_, _) => await RunImportAsync(copy: true);
        _packCard.IsVisible = false;
        _modePanel.Children.Add(_packCard);

        Body.Children.Add(_modePanel);

        // 进度
        var progressPanel = new StackPanel { Spacing = 8, IsVisible = false };
        progressPanel.Children.Add(_bar);
        progressPanel.Children.Add(_log);
        Body.Children.Add(progressPanel);
        _progress = progressPanel;

        _backButton = AddFooter("返回", () => { GoBack(); return Task.CompletedTask; });
        _backButton.IsVisible = false;
        _importButton = AddFooter("导入", GoToModeStep, primary: true);
        _importButton.IsEnabled = false;
    }

    private readonly StackPanel _progress;

    /// <summary>两种导入方式的选择卡片（大按钮）。</summary>
    private static Button BuildModeCard(string icon, string title, string note, bool isPrimary)
    {
        var card = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(14, 12),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var iconBorder = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Ui.Res(isPrimary ? "AccentBrushSoft" : "Panel2Brush"),
        };
        iconBorder.Child = Ui.Icon(icon, 20, isPrimary ? "AccentBrush" : "TextSecondaryBrush");
        panel.Children.Add(iconBorder);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        text.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        text.Children.Add(new TextBlock
        {
            Text = note,
            FontSize = 11.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20.9,   // 中文长句需要更宽松的行高
            MaxWidth = 440,
        });
        panel.Children.Add(text);
        card.Content = panel;
        return card;
    }

    private async Task PickFolderAsync()
    {
        if (_busy) return;
        var dir = await FilePicker.PickFolderAsync(this, "选择 Versions 目录或版本文件夹");
        if (dir is null) return;
        await ScanFolderAsync(dir);
    }

    private async Task PickPackAsync()
    {
        if (_busy) return;
        var file = await FilePicker.PickFileAsync(this, "选择 Modrinth 整合包", "整合包", "*.mrpack");
        if (file is null) return;
        await ScanPackAsync(file);
    }

    /// <summary>读 .mrpack 里的 modrinth.index.json，返回（名称 / MC 版本 / 加载器 / 文件数）。</summary>
    private static (string Name, string Mc, string Loader, int Files) ReadPackInfo(string mrpack)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(mrpack);
        var entry = zip.GetEntry("modrinth.index.json") ?? throw new InvalidDataException("包里没有 modrinth.index.json");
        // StreamReader 要显式释放：不释放的话包内的 entry 流一直开着，包文件被锁住
        using var reader = new System.IO.StreamReader(entry.Open());
        using var doc = System.Text.Json.JsonDocument.Parse(reader.ReadToEnd());
        var root = doc.RootElement;
        var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var mc = "";
        var loader = "原版";
        if (root.TryGetProperty("dependencies", out var deps))
        {
            foreach (var kv in deps.EnumerateObject())
            {
                if (kv.Name == "minecraft") mc = kv.Value.GetString() ?? "";
                else if (kv.Name == "fabric-loader") loader = "Fabric " + kv.Value.GetString();
                else if (kv.Name == "quilt-loader") loader = "Quilt " + kv.Value.GetString();
                else if (kv.Name == "forge") loader = "Forge " + kv.Value.GetString();
                else if (kv.Name == "neoforge") loader = "NeoForge " + kv.Value.GetString();
            }
        }
        var files = root.TryGetProperty("files", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.Array
            ? f.GetArrayLength() : 0;
        return (string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(mrpack) : name, mc, loader, files);
    }

    /// <summary>识别所选的 .mrpack 文件（Modrinth 整合包格式）。</summary>
    private async Task ScanPackAsync(string file)
    {
        _packPath = null;
        _candidates.Clear();
        _checks.Clear();
        _versionList.Children.Clear();
        _pathText.Text = file;

        var kind = ModpackInstaller.DetectKind(file);
        if (kind != "mrpack")
        {
            _status.Text = kind == "curse"
                ? "这是 CurseForge 整合包——请在实例库的「导入整合包」入口安装（它需要 CurseForge API Key 下载模组）。"
                : "不是有效的 Modrinth 整合包（包里缺 modrinth.index.json）。";
            _importButton!.IsEnabled = false;
            return;
        }

        try
        {
            var (name, mc, loader, files) = ReadPackInfo(file);
            _packPath = file;
            var infoText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            infoText.Children.Add(new TextBlock
            {
                Text = name + "   ·   Modrinth 整合包（.mrpack）",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
            });
            infoText.Children.Add(new TextBlock
            {
                Text = $"Minecraft {mc}  ·  {loader}  ·  需下载 {files} 个文件",
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20.2,   // 中文长句需要更宽松的行高
            });
            _versionList.Children.Add(new Border
            {
                Padding = new Thickness(11, 8),
                CornerRadius = new CornerRadius(9),
                Background = Ui.Res("Panel2Brush"),
                Child = infoText,
            });
            _status.Text = "已识别 Modrinth 格式整合包，点「安装」继续。";
            _importButton!.Content = "安装";
            _importButton!.IsEnabled = true;
        }
        catch (Exception ex)
        {
            _status.Text = "读取整合包信息失败：" + ex.Message;
            _importButton!.IsEnabled = false;
        }
        await Task.CompletedTask;
    }

    /// <summary>识别所选文件夹：游戏根目录（含 versions）/ versions 目录本身 / 具体版本文件夹。同时区分 .minecraft 与 Modrinth 两种格式。</summary>
    private async Task ScanFolderAsync(string dir)
    {
        // 文件夹选择器返回的路径**末尾带斜杠**（如 D:\xxx\versions\1.21.11\）。
        // Path.GetFileName() 对带尾斜杠的路径返回空串，导致拼出的 json 路径变成 "\.json"，
        // 于是「直接选版本文件夹」永远识别失败 —— 而选上层 versions 目录时
        // 走的是 EnumerateDirectories（不带尾斜杠），所以正常。
        // 必须在入口处先规范化。
        if (!string.IsNullOrWhiteSpace(dir))
            dir = Path.TrimEndingDirectorySeparator(dir);
        _packPath = null;
        _importButton!.Content = "导入";
        _candidates.Clear();
        _checks.Clear();
        _versionList.Children.Clear();
        _pathText.Text = dir;

        try
        {
            string versionsDir;
            // 选中的是具体版本文件夹时，只导入这一个，不扫旁边的兄弟版本。
            string? singleVersionDir = null;
            if (Directory.Exists(Path.Combine(dir, "versions")))
            {
                versionsDir = Path.Combine(dir, "versions"); // 游戏根目录（.minecraft 或 Modrinth 实例）
            }
            else if (Path.GetFileName(dir).Equals("versions", StringComparison.OrdinalIgnoreCase))
            {
                versionsDir = dir;                           // versions 目录本身
            }
            else if (File.Exists(Path.Combine(dir, Path.GetFileName(dir) + ".json")))
            {
                versionsDir = Path.GetDirectoryName(dir)!;
                singleVersionDir = dir;                      // 就是版本文件夹本身
            }
            else if (Directory.EnumerateDirectories(dir).Any(d => File.Exists(Path.Combine(d, Path.GetFileName(d) + ".json"))))
            {
                versionsDir = dir;                            // 里面全是版本文件夹
            }
            else
            {
                _status.Text = "没有找到任何版本（需要 versions/<名字>/<名字>.json 结构，或选 .mrpack 文件）。";
                _importButton!.IsEnabled = false;
                return;
            }

            // 格式区分：Modrinth App 实例根下有 modrinth.index.json；传统 .minecraft 没有
            var root = Path.GetDirectoryName(Path.GetFullPath(versionsDir))!;
            var isModrinth = ModpackInstaller.IsModrinthInstanceRoot(root);
            _versionsRoot = versionsDir;

            var found = new List<McInstance>();
            var subDirs = singleVersionDir is not null
                ? new[] { singleVersionDir }
                : Directory.EnumerateDirectories(versionsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var sub in subDirs)
            {
                try
                {
                    var inst = _app.Game.BuildInstance(root, sub, computeSize: false);
                    if (inst is not null) found.Add(inst);
                }
                catch { /* 损坏的版本目录跳过 */ }
            }

            if (found.Count == 0)
            {
                _status.Text = "这个文件夹里没有找到任何版本。";
                _importButton!.IsEnabled = false;
                return;
            }

            _candidates.AddRange(found);
            foreach (var inst in found)
            {
                var row = BuildCandidateRow(inst, selectable: found.Count > 1, modrinthRoot: isModrinth);
                _versionList.Children.Add(row);
            }

            var single = found.Count == 1;
            _status.Text = (singleVersionDir is not null
                ? $"已选定版本「{Path.GetFileName(singleVersionDir)}」，点「导入」继续。"
                : single
                    ? "找到 1 个版本，点「导入」继续。"
                    : $"找到 {found.Count} 个版本，勾选要导入的（默认全不选），点「导入」继续。")
                + (isModrinth ? "\n已识别 Modrinth 格式实例——复制导入时会把模组/配置/存档等内容一起搬进隔离实例。" : "");
            _importButton!.IsEnabled = true;
            await RefreshModeSummaryAsync();
        }
        catch (Exception ex)
        {
            _status.Text = "识别失败：" + ex.Message;
            _importButton!.IsEnabled = false;
        }
        await Task.CompletedTask;
    }

    private Control BuildCandidateRow(McInstance inst, bool selectable, bool modrinthRoot)
    {
        var row = new Border
        {
            Padding = new Thickness(11, 8),
            CornerRadius = new CornerRadius(9),
            Background = Ui.Res("Panel2Brush"),
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (selectable)
        {
            // 默认全不选：批量导入时用户通常只想要其中几个，全选会导致误导入一堆。
            var check = new CheckBox { IsChecked = false, VerticalAlignment = VerticalAlignment.Center };
            _checks[inst.Dir] = check;
            panel.Children.Add(check);
        }

        // 格式徽章：Modrinth 实例用专属徽章区分 .minecraft 格式
        if (modrinthRoot)
        {
            panel.Children.Add(new Border
            {
                Padding = new Thickness(6, 2),
                CornerRadius = new CornerRadius(5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Ui.Res("AccentBrushSoft"),
                Child = new TextBlock
                {
                    Text = "Modrinth",
                    FontSize = 10.5,
                    Foreground = Ui.Res("AccentBrush"),
                },
            });
        }

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = inst.Name + (inst.Loaders.Count > 0 ? "  ·  " + inst.LoaderText : ""),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        });
        var sub = inst.InheritsFrom is { Length: > 0 } ? $"继承自 {inst.InheritsFrom}" : "独立版本";
        if (!File.Exists(Path.Combine(_versionsRoot, inst.InheritsFrom ?? "", (inst.InheritsFrom ?? "") + ".json")) && inst.InheritsFrom is { Length: > 0 })
            sub += "（父版本不在旁边，复制导入时会尝试一并复制；引用导入需要父版本在原位置）";
        text.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(text);
        row.Child = panel;
        return row;
    }

    private async Task RefreshModeSummaryAsync()
    {
        var selected = SelectedCandidates();
        if (selected.Count == 0)
        {
            _modeSummary.Text = "请先勾选要导入的版本。";
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _modeSummary.Text = selected.Count == 1
                ? $"准备导入「{Path.GetFileName(selected[0])}」——选择下面一种导入方式："
                : $"准备导入 {selected.Count} 个版本——选择下面一种导入方式：";
        });
        await Task.CompletedTask;
    }

    /// <summary>
    /// 收集用户勾选的版本目录。
    ///
    /// 只有 1 个候选时也走勾选判断：用户可能就是想关掉它（比如点错了目录）。
    /// 一个都没勾时返回空列表，由调用方提示「请至少选一个」，而不是悄悄全导。
    /// </summary>
    private List<string> SelectedCandidates()
    {
        if (_checks.Count == 0)
            return _candidates.Select(c => c.Dir).ToList();

        return _candidates
            .Where(c => _checks.TryGetValue(c.Dir, out var box) && box.IsChecked == true)
            .Select(c => c.Dir)
            .ToList();
    }

    private async Task GoToModeStep()
    {
        if (_packPath is not null)
        {
            var (name, _, _, _) = ReadPackInfo(_packPath);
            await Dispatcher.UIThread.InvokeAsync(() =>
                _modeSummary.Text = $"准备安装整合包「{name}」到下面选定的游戏目录（会新建一个隔离实例）：");
            _copyTitle.IsVisible = false;
            _copyCard.IsVisible = false;
            _refTitle.IsVisible = false;
            _refCard.IsVisible = false;
            _refHint.IsVisible = false;
            _packCard.IsVisible = true;
            _listScroll.IsVisible = false;
            _status.IsVisible = false;
            _modePanel.IsVisible = true;
            _backButton!.IsVisible = true;
            _importButton!.IsVisible = false;
            return;
        }

        var selected = SelectedCandidates();
        if (selected.Count == 0)
        {
            SetStatus("请至少勾选一个版本");
            return;
        }
        await RefreshModeSummaryAsync();
        _listScroll.IsVisible = false;
        _status.IsVisible = false;
        _modePanel.IsVisible = true;
        _backButton!.IsVisible = true;
        _importButton!.IsVisible = false;
    }

    private void GoBack()
    {
        _modePanel.IsVisible = false;
        _listScroll.IsVisible = !_isPackScan;
        _status.IsVisible = true;
        _backButton!.IsVisible = false;
        _importButton!.IsVisible = true;
    }

    /// <summary>当前列表显示的是 .mrpack 整合包信息（而非版本文件夹候选）。</summary>
    private bool _isPackScan => _packPath is not null;

    private async Task RunImportAsync(bool copy)
    {
        if (_busy) return;
        if (_packPath is not null)
        {
            await RunPackInstallAsync();
            return;
        }
        var selected = SelectedCandidates();
        if (selected.Count == 0)
        {
            SetStatus("请至少勾选一个版本。");
            return;
        }

        string? targetDir = null;
        if (copy)
        {
            targetDir = _targetDirBox.SelectedItem as string ?? _app.Settings.GameDirs.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                SetStatus("请先选择复制到哪个游戏目录");
                return;
            }
        }

        _busy = true;
        _backButton!.IsVisible = false;
        _modePanel.IsVisible = false;
        _progress.IsVisible = true;
        _bar.IsVisible = true;
        if (_importButton is not null) _importButton.IsEnabled = false;

        void Append(string line) => Dispatcher.UIThread.Post(() =>
        {
            _log.Text = string.IsNullOrEmpty(_log.Text) ? line : _log.Text + Environment.NewLine + line;
            _log.CaretIndex = _log.Text?.Length ?? 0;
        });

        try
        {
            var ok = 0;
            foreach (var dir in selected)
            {
                try
                {
                    McInstance? inst;
                    if (copy)
                    {
                        Append($"[复制] {Path.GetFileName(dir)} → {targetDir}");
                        inst = await _app.Instances.ImportCopyAsync(dir, targetDir!, Append, CancellationToken.None);
                    }
                    else
                    {
                        Append($"[引用] {Path.GetFileName(dir)}（文件留在原位置）");
                        inst = await _app.Instances.RegisterExternalAsync(dir, CancellationToken.None);
                    }
                    if (inst is not null)
                    {
                        FirstImported ??= inst;
                        if (inst.IsExternal && string.IsNullOrEmpty(inst.DisplayName))
                        {
                            inst.DisplayName = inst.Name;
                        }
                    }
                    ok++;
                }
                catch (Exception ex)
                {
                    Append($"✗ {Path.GetFileName(dir)} 导入失败：{ex.Message}");
                    Log.Error("Import", ex.ToString());
                }
            }

            Append(ok == selected.Count
                ? $"完成：{ok} 个版本已导入，可以在实例库里看到它们了。"
                : $"完成 {ok}/{selected.Count} 个，失败的见上方日志。");
            SetStatus(ok > 0 ? $"已导入 {ok} 个版本" : "导入失败，详见日志");
            _bar.IsVisible = false;
            if (ok > 0)
            {
                if (_app.Settings.SelectedInstance is null && FirstImported is not null)
                {
                    _app.Settings.SelectedInstance = FirstImported.Name;
                    _app.Settings.Save();
                }
                await Task.Delay(600);
                Close(FirstImported);
            }
            else
            {
                _busy = false;
                GoBack();
            }
        }
        catch (Exception ex)
        {
            Append("导入失败：" + ex.Message);
            Log.Error("Import", ex.ToString());
            _busy = false;
            _bar.IsVisible = false;
            GoBack();
        }
    }

    /// <summary>安装 .mrpack 整合包（Modrinth 格式）到选定的游戏目录。</summary>
    private async Task RunPackInstallAsync()
    {
        var targetDir = _targetDirBox.SelectedItem as string ?? _app.Settings.GameDirs.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            SetStatus("请先选择安装到哪个游戏目录");
            return;
        }

        _busy = true;
        _backButton!.IsVisible = false;
        _modePanel.IsVisible = false;
        _progress.IsVisible = true;
        _bar.IsVisible = true;
        if (_importButton is not null) _importButton.IsEnabled = false;

        void Append(string line) => Dispatcher.UIThread.Post(() =>
        {
            _log.Text = string.IsNullOrEmpty(_log.Text) ? line : _log.Text + Environment.NewLine + line;
            _log.CaretIndex = _log.Text?.Length ?? 0;
        });

        try
        {
            Append($"[整合包] {Path.GetFileName(_packPath)} → {targetDir}");
            var installer = new ModpackInstaller(_app);
            var result = await installer.InstallMrpackInDirAsync(_packPath!, targetDir, Append, CancellationToken.None);
            if (result.Ok)
            {
                Append($"完成：{result.Message}，实例「{result.InstanceName}」已创建。");
                SetStatus("整合包安装完成");
                FirstImported = _app.Instances.FindByName(result.InstanceName);
                if (_app.Settings.SelectedInstance is null && FirstImported is not null)
                {
                    _app.Settings.SelectedInstance = FirstImported.Name;
                    _app.Settings.Save();
                }
                _bar.IsVisible = false;
                await Task.Delay(600);
                Close(FirstImported);
            }
            else
            {
                Append("✗ 安装失败：" + result.Message);
                SetStatus("安装失败，详见日志");
                _busy = false;
                _bar.IsVisible = false;
                GoBack();
            }
        }
        catch (Exception ex)
        {
            Append("安装失败：" + ex.Message);
            Log.Error("Import", ex.ToString());
            _busy = false;
            _bar.IsVisible = false;
            GoBack();
        }
    }
}
