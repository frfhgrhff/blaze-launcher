using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 崩溃分析窗口。
///
/// 数据不是「猜」出来的：<see cref="CrashAnalyzer"/> 会真的去读实例下的
/// crash-reports/*.txt、logs/latest.log、logs/debug.log、hs_err_pid*.log 和启动器日志，
/// 每条结论都带着命中的原始行（文件 + 行号）。这个窗口只负责：
///   · 把结论按严重度排好，一条一张卡片（标题 / 原因 / 证据 / 可执行建议）；
///   · 原始日志折叠起来备查；
///   · 一键复制诊断、打开 crash-reports、打开日志；
///   · 如果一份游戏日志都没有，明确写「未找到崩溃日志」，不拿启动器输出冒充。
/// </summary>
public sealed class CrashDialog : DialogBase
{
private readonly CrashAnalysis _analysis;
    private readonly McInstance? _instance;
    private readonly string _clipboardText;

    private CrashDialog(string title, string subtitle, CrashAnalysis analysis,
        IReadOnlyList<string> output, McInstance? instance)
        : base(title, subtitle, 680)
    {
_analysis = analysis;
        _instance = instance;
        _clipboardText = BuildClipboardText(analysis, output);

        Body.Children.Add(BuildStatusBanner(analysis, output));

        if (analysis.Findings.Count == 0)
        {
            Body.Children.Add(BuildNoFindingCard(analysis));
        }
        else
        {
            for (var i = 0; i < analysis.Top.Count; i++)
                Body.Children.Add(BuildFindingCard(analysis.Top[i], primary: i == 0));

            if (analysis.Others.Count > 0)
                Body.Children.Add(BuildOthers(analysis.Others));
        }

        if (analysis.FoundFiles.Count > 0)
            Body.Children.Add(BuildFileSection(analysis.FoundFiles));

        var tail = analysis.LogTail.Count > 0
            ? analysis.LogTail
            : output.Count > 0 ? output.TakeLast(200).ToList() : Array.Empty<string>();
        if (tail.Count > 0)
            Body.Children.Add(BuildRawLog(tail, analysis.TailSource));

        AddFooter("复制诊断", CopyDiagnosis);
        AddFooter("导出报告", ExportReport);
        AddFooter("打开日志", OpenLogs);
        AddFooter("打开 crash-reports", OpenCrashReports);
        AddFooter("关闭", () =>
        {
            Close();
            return Task.CompletedTask;
        }, primary: true);
    }

    // ---------------------------------------------------------------- 对外入口

    /// <summary>启动失败 / 游戏异常退出：用真实日志做规则分析。</summary>
    public static Task ShowAsync(Window owner, McInstance instance, LaunchDiagnosis diagnosis, IReadOnlyList<string> output)
    {
        var analysis = CrashAnalyzer.Analyze(instance, diagnosis.ExitCode, output, diagnosis.SecondsSinceLaunch);

        // 没有任何游戏日志时，启动器自己的诊断仍然是有价值的信息（例如「目录不可写」），
        // 但必须保留 FoundFiles 为空，让窗口明确显示「未找到崩溃日志」。
        if (!analysis.IsCrash && !string.IsNullOrWhiteSpace(diagnosis.Summary))
        {
            analysis = CrashAnalyzer.FromDiagnosis(diagnosis) with
            {
                FoundFiles = analysis.FoundFiles,
                ContentRoot = analysis.ContentRoot,
                LatestLog = analysis.LatestLog,
                CrashReport = analysis.CrashReport,
                LogTail = analysis.LogTail,
                TailSource = analysis.TailSource,
                Basis = analysis.HasGameLogs ? analysis.Basis : "依据启动器诊断（没有游戏日志）",
            };
        }

        var name = instance.DisplayName ?? instance.Name;
        var subtitle = $"{name}" +
                       (string.IsNullOrEmpty(instance.VersionId) ? "" : $"（{instance.VersionId}）") +
                       $" · 退出码 {diagnosis.ExitCode}";
        return new CrashDialog("游戏崩溃分析", subtitle, analysis, output, instance).ShowDialog(owner);
    }

    /// <summary>启动前的环境检查失败（没有游戏输出，只有一句原因）。</summary>
    public static Task ShowEnvironmentAsync(Window owner, McInstance instance, string message)
    {
        var diagnosis = new LaunchDiagnosis(
            "当前环境无法写入游戏目录",
            "启动器在拉起游戏前就发现目录不可写，已经提前中止，避免游戏读到一半崩掉。",
            message.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                   .Select(l => l.TrimStart('·', ' ').Trim())
                   .Where(l => l.Length > 0)
                   .ToList(),
            null,
            true);
        var analysis = CrashAnalyzer.FromDiagnosis(diagnosis) with
        {
            ContentRoot = instance.ContentRoot,
            Basis = "依据启动器环境预检（游戏还没启动，没有日志）",
        };
        var name = instance.DisplayName ?? instance.Name;
        return new CrashDialog("启动失败", name, analysis, Array.Empty<string>(), instance).ShowDialog(owner);
    }

    /// <summary>仅供界面截图自查：用真实样本目录跑一遍规则分析，保证展示的是分析结果而不是写死的文案。</summary>
    internal static CrashDialog CreateSample(McInstance? instance)
    {
        var root = Path.Combine(Paths.CacheDir, "crash-dialog-sample");
        CrashAnalyzer.EnsureSamples(root);
        var sample = Path.Combine(root, "oom");
        var analysis = CrashAnalyzer.Analyze(sample, 1, Array.Empty<string>());
        var name = instance?.DisplayName ?? instance?.Name ?? "1.20.1-Fabric";
        return new CrashDialog("游戏崩溃分析", $"{name} · 退出码 1", analysis, Array.Empty<string>(), instance);
    }

    // ---------------------------------------------------------------- 状态横幅

    private static Control BuildStatusBanner(CrashAnalysis analysis, IReadOnlyList<string> output)
    {
        var head = new StackPanel { Spacing = 6 };

        if (!analysis.HasGameLogs)
        {
            // 没有 crash-report / latest.log / hs_err：明确说没有，不用「疑似」糊弄。
            head.Children.Add(Ui.Pill("未找到崩溃日志", "DangerBrush", "Panel2Brush"));
            head.Children.Add(new TextBlock
            {
                Text = "启动器在本实例里没有找到 crash-reports/*.txt、logs/latest.log、logs/debug.log 或 hs_err_pid*.log。",
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19.4,   // 中文长句需要更宽松的行高
                Foreground = Ui.Res("TextPrimaryBrush"),
            });
            head.Children.Add(new TextBlock
            {
                Text = output.Count > 0
                    ? $"下面只能依据启动器实时捕获的 {output.Count} 行输出和退出码判断；日志可能已被清理，或游戏崩溃在写入日志之前。"
                    : "没有任何游戏输出可用于分析。请重试一次启动；如果仍然没有日志，检查实例目录是否被安全软件拦截写入。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18.6,   // 中文长句需要更宽松的行高
                Foreground = Ui.Res("TextSecondaryBrush"),
            });
            return Accent(head, "DangerBrush");
        }

        var files = string.Join("、", analysis.FoundFiles.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Take(4));
        head.Children.Add(Ui.Pill($"已读取 {analysis.FoundFiles.Count} 份日志", "SuccessBrush", "Panel2Brush"));
        head.Children.Add(new TextBlock
        {
            Text = analysis.Basis,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextPrimaryBrush"),
        });
        head.Children.Add(new TextBlock
        {
            Text = files + (analysis.CrashTime is { } t ? $" · 崩溃时间 {t:yyyy-MM-dd HH:mm:ss}" : ""),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextMutedBrush"),
        });
        return Accent(head, "AccentBrush");
    }

    private static Border Accent(Control child, string brushKey) => new()
    {
        Background = Ui.Res("Panel2Brush"),
        BorderBrush = Ui.Res(brushKey),
        BorderThickness = new Thickness(3, 0, 0, 0),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14, 12),
        Child = child,
    };

    // ---------------------------------------------------------------- 结论卡片

    private Control BuildFindingCard(CrashFinding finding, bool primary)
    {
        var (severity, brush) = Severity(finding);
        var panel = new StackPanel { Spacing = 9 };

        var title = new TextBlock
        {
            Text = finding.Title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21.7,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextPrimaryBrush"),
        };
        var tags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        tags.Children.Add(Ui.Pill(severity, brush, "AppBrush"));
        tags.Children.Add(Ui.Pill($"{finding.KindText} · {finding.Percent}%", "TextSecondaryBrush", "AppBrush"));

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(title);
        Grid.SetColumn(tags, 1);
        tags.Margin = new Thickness(10, 0, 0, 0);
        head.Children.Add(tags);
        panel.Children.Add(head);

        panel.Children.Add(new TextBlock
        {
            Text = finding.Cause,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextSecondaryBrush"),
        });

        if (finding.Evidence.Count > 0)
        {
            panel.Children.Add(SectionTitle("命中的原始日志"));
            foreach (var evidence in finding.Evidence.Take(primary ? 3 : 2))
                panel.Children.Add(BuildEvidenceRow(evidence));
        }

        if (finding.Advice.Count > 0)
        {
            panel.Children.Add(SectionTitle("可执行建议"));
            for (var i = 0; i < finding.Advice.Count; i++)
                panel.Children.Add(BuildAdviceRow(i + 1, finding.Advice[i]));
        }

        return new Border
        {
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res(primary ? brush : "BorderBrushSoft"),
            BorderThickness = new Thickness(primary ? 2 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12),
            Child = panel,
        };
    }

    private Control BuildEvidenceRow(CrashEvidence evidence)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        var where = new Border
        {
            Background = Ui.Res("AppBrush"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = evidence.Display,
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                Foreground = Ui.Res("TextMutedBrush"),
            },
        };
        grid.Children.Add(where);

        var text = new TextBlock
        {
            Text = evidence.Text,
            FontSize = 11,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextSecondaryBrush"),
            Margin = new Thickness(10, 1, 0, 0),
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        return grid;
    }

    private Control BuildAdviceRow(int index, CrashAdvice advice)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        grid.Children.Add(new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Res("AppBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = index.ToString(),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Ui.Res("TextSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });

        var label = new TextBlock
        {
            Text = advice.Text,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextSecondaryBrush"),
            Margin = new Thickness(10, 1, 8, 0),
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        if (advice.Fix is { Kind: not CrashFixKind.None } fix)
        {
            var caption = string.IsNullOrWhiteSpace(fix.Label) ? "执行" : fix.Label;
            if (caption.Length > 22) caption = caption[..20] + "…";
            var button = MiniButton(caption, () => RunFix(fix), fix.Mutates);
            Grid.SetColumn(button, 2);
            button.VerticalAlignment = VerticalAlignment.Top;
            grid.Children.Add(button);
        }

        return grid;
    }

    private Control BuildOthers(IReadOnlyList<CrashFinding> others)
    {
        var list = new StackPanel { Spacing = 10 };
        foreach (var finding in others)
            list.Children.Add(BuildFindingCard(finding, primary: false));

        return new Expander
        {
            Header = new TextBlock
            {
                Text = $"其他可能原因（{others.Count} 条）",
                FontSize = 12,
                Foreground = Ui.Res("TextSecondaryBrush"),
            },
            IsExpanded = false,
            Content = list,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    private static Control BuildNoFindingCard(CrashAnalysis analysis)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Ui.Pill("没有识别出崩溃特征", "SuccessBrush", "Panel2Brush"));
        panel.Children.Add(new TextBlock
        {
            Text = analysis.ExitCode == 0
                ? "这次进程是正常退出（退出码 0），日志里也没有崩溃特征。"
                : $"退出码 {analysis.ExitCode}，但日志里没有匹配到已知的崩溃特征。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextSecondaryBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "展开下面的原始日志，搜索第一条 “Exception” 或 “Caused by”；如果是刚加/换了模组，先禁用最近改动的那个再试。",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextMutedBrush"),
        });
        return Accent(panel, "BorderBrushSoft");
    }

    private static Control BuildFileSection(IReadOnlyList<string> files)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(SectionTitle("本次读取的文件"));
        foreach (var file in files.Take(6))
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            line.Children.Add(Ui.Pill(Path.GetFileName(file), "TextSecondaryBrush", "Panel2Brush"));
            var path = new TextBlock
            {
                Text = file,
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16.3,   // 中文长句需要更宽松的行高
                Margin = new Thickness(8, 2, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(path, 1);
            line.Children.Add(path);
            panel.Children.Add(line);
        }
        return panel;
    }

    private static Control BuildRawLog(IReadOnlyList<string> tail, string source)
    {
        var box = LogBox(220);
        box.Text = string.Join(Environment.NewLine, tail);
        return new Expander
        {
            Header = new TextBlock
            {
                Text = $"原始日志（{source} · 最后 {tail.Count} 行）",
                FontSize = 12,
                Foreground = Ui.Res("TextSecondaryBrush"),
            },
            IsExpanded = false,
            Content = box,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 0),
        };
    }

    // ---------------------------------------------------------------- 动作

    private async Task RunFix(CrashFix fix)
    {
        var app = (Application.Current as App)?.Services;
        var root = _instance?.ContentRoot ?? _analysis.ContentRoot;
        try
        {
            switch (fix.Kind)
            {
                case CrashFixKind.RaiseMemory:
                {
                    if (_instance is null || app is null) { SetStatus("没有可修改的实例"); return; }
                    if (!int.TryParse(fix.Value, out var mb) || mb is < 512 or > 6144)
                    {
                        SetStatus("内存值不合法：" + fix.Value);
                        return;
                    }
                    _instance.MemoryMb = mb;
                    var saved = app.Game.SaveInstanceMetadata(_instance);
                    SetStatus(saved ? $"本实例最大内存已设为 {mb} MB" : "内存已改，但写入实例配置失败");
                    if (saved)
                    {
                        Toast.Show(this, $"内存已设为 {mb} MB，下次启动生效", ToastKind.Success, 4200);
                        Log.Info("Crash", $"按诊断建议把 {_instance.Name} 最大内存改为 {mb} MB");
                    }
                    return;
                }

                case CrashFixKind.DisableMod:
                {
                    if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(fix.Value)) { SetStatus("没有可禁用的模组路径"); return; }
                    var ok = CrashAnalyzer.TryDisableMod(root, fix.Value, out var disabled, out var error);
                    SetStatus(ok ? "已移到 mods-disabled：" + Path.GetFileName(disabled) : "禁用失败：" + error);
                    if (ok)
                    {
                        Toast.Show(this, "模组已禁用，可在 mods-disabled 移回", ToastKind.Success, 4200);
                        Log.Info("Crash", $"按诊断建议禁用模组 {Path.GetFileName(disabled)}");
                    }
                    return;
                }

                case CrashFixKind.FixPermission:
                {
                    if (string.IsNullOrEmpty(root)) { SetStatus("没有实例目录"); return; }
                    SetStatus("正在接管所有权并重新授权…");
                    var ok = await Task.Run(() => FsGuard.TryGrant(root));
                    SetStatus(ok ? "目录权限已修复，重新启动试试" : "修复失败，请以管理员身份运行启动器");
                    if (ok) Toast.Show(this, "目录权限已修复", ToastKind.Success, 4000);
                    return;
                }

                case CrashFixKind.OpenMods:
                    OpenDir(root, "mods");
                    return;
                case CrashFixKind.OpenResourcePacks:
                    OpenDir(root, "resourcepacks");
                    return;
                case CrashFixKind.OpenSaves:
                    OpenDir(root, "saves");
                    return;
                case CrashFixKind.OpenLogs:
                    await OpenLogs();
                    return;
                case CrashFixKind.OpenPath:
                    App.OpenUrl(fix.Value ?? root ?? "");
                    return;

                case CrashFixKind.OpenInstanceSettings:
                {
                    if (_instance is null || app is null) { SetStatus("没有可打开的实例设置"); return; }
                    await new InstanceSettingsDialog(app, _instance).ShowDialog(this);
                    return;
                }

                case CrashFixKind.OpenDownload:
                {
                    // 主窗口有「资源下载」页：直接导航过去比丢一个浏览器链接更贴近启动器。
                    var owner = Owner as MainWindow;
                    if (owner is not null)
                    {
                        Close();
                        owner.Navigate(NavKey.Download);
                    }
                    else
                    {
                        OpenDir(root, "mods");
                        SetStatus("请在「资源下载」按实例版本筛选");
                    }
                    return;
                }

                case CrashFixKind.OpenDeviceManager:
                    App.OpenUrl("devmgmt.msc");
                    SetStatus("已打开设备管理器：在「显示适配器」里更新驱动");
                    return;

                case CrashFixKind.CopyReport:
                    await CopyDiagnosis();
                    return;

                default:
                    return;
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
            Toast.Show(this, ex.Message, ToastKind.Error, 5000);
        }
    }

    private void OpenDir(string? root, string sub)
    {
        if (string.IsNullOrEmpty(root)) { SetStatus("没有实例目录"); return; }
        var dir = Path.Combine(root, sub);
        if (Directory.Exists(dir))
        {
            App.OpenUrl(dir);
            return;
        }
        var parent = Path.GetDirectoryName(dir);
        App.OpenUrl(Directory.Exists(parent) ? parent! : root);
        SetStatus($"该实例还没有 {sub} 目录");
    }

    private Task OpenLogs()
    {
        var latest = _analysis.LatestLog;
        if (!string.IsNullOrEmpty(latest) && File.Exists(latest)) App.OpenUrl(latest);
        else if (_analysis.ContentRoot is { } root && Directory.Exists(Path.Combine(root, "logs")))
            App.OpenUrl(Path.Combine(root, "logs"));
        else if (Directory.Exists(Paths.LogsDir))
            App.OpenUrl(Paths.LogsDir);
        else SetStatus("没有找到日志目录");
        return Task.CompletedTask;
    }

    private Task OpenCrashReports()
    {
        var root = _analysis.ContentRoot ?? _instance?.ContentRoot;
        if (string.IsNullOrEmpty(root)) { SetStatus("没有实例目录"); return Task.CompletedTask; }

        var dir = Path.Combine(root, "crash-reports");
        if (Directory.Exists(dir))
        {
            App.OpenUrl(dir);
            return Task.CompletedTask;
        }

        App.OpenUrl(root);
        SetStatus("该实例还没有 crash-reports 目录");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 把诊断导出成一个自包含的文本文件，方便直接发给别人 / 贴论坛。
    ///
    /// 和「复制诊断」的区别：
    ///   · 复制适合快速贴到聊天窗口
    ///   · 导出会额外带上完整环境信息（系统、Java、内存、模组列表、原始日志尾部），
    ///     这些是别人判断问题根因时最需要的东西，但复制到剪贴板太长
    /// </summary>
    private async Task ExportReport()
    {
        try
        {
            var name = $"breeze-crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            var path = await Quartzcraft.Core.FilePicker.SaveFileAsync(this, "导出崩溃报告", name, "文本文件", ".txt");
            if (string.IsNullOrWhiteSpace(path)) return;

            var report = new System.Text.StringBuilder();
            report.AppendLine("==== Breeze Launcher 崩溃报告 ====");
            report.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            report.AppendLine($"启动器版本：{Views.Ui.AppVersion}");
            report.AppendLine();

            // 环境信息：别人定位问题时最需要的部分
            report.AppendLine("---- 环境 ----");
            report.AppendLine($"操作系统：{Environment.OSVersion}");
            report.AppendLine($"处理器架构：{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
            report.AppendLine($"运行时：.NET {Environment.Version}");
            try { report.AppendLine($"可用内存：{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024} MB"); } catch { }
            report.AppendLine();

            report.AppendLine("---- 诊断 ----");
            report.AppendLine(_clipboardText);
            report.AppendLine();

            await File.WriteAllTextAsync(path, report.ToString(), new System.Text.UTF8Encoding(false));
            SetStatus("报告已导出：" + Path.GetFileName(path));
            Toast.Show(this, "崩溃报告已导出", ToastKind.Success, 3000);

            // 顺手打开所在文件夹，省得用户再去找
            try { global::Quartzcraft.App.OpenUrl(Path.GetDirectoryName(path)!); } catch { }
        }
        catch (Exception ex)
        {
            SetStatus("导出失败：" + ex.Message);
        }
    }

    private async Task CopyDiagnosis()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            SetStatus("剪贴板不可用");
            return;
        }
        await clipboard.SetTextAsync(_clipboardText);
        SetStatus("诊断已复制到剪贴板");
        Toast.Show(this, "诊断已复制", ToastKind.Success, 3000);
    }

    // ---------------------------------------------------------------- 文案

    private static (string Label, string Brush) Severity(CrashFinding finding)
    {
        if (finding.Confidence >= 0.85) return ("严重", "DangerBrush");
        if (finding.Confidence >= 0.65) return ("中等", "WarningBrush");
        return ("提示", "AccentBrush");
    }

    private static Button MiniButton(string text, Func<Task> action, bool accent) => new Button
    {
        Content = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = accent ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = accent ? Brushes.White : Ui.Res("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        },
        Classes = { accent ? "primary" : "ghost" },
        Padding = new Thickness(10, 4),
        VerticalAlignment = VerticalAlignment.Top,
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
    }.Also(button =>
    {
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex) { Log.Warn("Crash", "执行修复动作失败：" + ex.Message); }
        };
    });

    private string BuildClipboardText(CrashAnalysis analysis, IReadOnlyList<string> output)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【Breeze Launcher · 崩溃诊断】");
        if (_instance is not null)
            sb.AppendLine($"实例：{_instance.DisplayName ?? _instance.Name}（{_instance.VersionId}）");
        sb.AppendLine($"退出码：{analysis.ExitCode}" +
                      (analysis.CrashTime is { } t ? $" · 崩溃时间：{t:yyyy-MM-dd HH:mm:ss}" : "") +
                      (analysis.SecondsSinceLaunch is { } s ? $" · 存活：{s:0} 秒" : ""));
        sb.AppendLine($"依据：{analysis.Basis}");
        sb.AppendLine($"读取：{(analysis.FoundFiles.Count == 0 ? "未找到崩溃日志" : string.Join("；", analysis.FoundFiles))}");
        sb.AppendLine();

        if (analysis.Findings.Count == 0)
        {
            sb.AppendLine("结论：没有识别出崩溃特征。");
        }
        else
        {
            foreach (var finding in analysis.Findings)
            {
                var (severity, _) = Severity(finding);
                sb.AppendLine($"■ [{severity} {finding.Percent}%] {finding.Title}");
                sb.AppendLine("  原因：" + finding.Cause);
                foreach (var evidence in finding.Evidence)
                    sb.AppendLine($"  证据：{evidence.Display}  {evidence.Text}");
                foreach (var advice in finding.Advice)
                    sb.AppendLine("  建议：" + advice.Text);
                sb.AppendLine();
            }
        }

        var tail = analysis.LogTail.Count > 0 ? analysis.LogTail : output.TakeLast(80).ToList();
        if (tail.Count > 0)
        {
            sb.AppendLine("---- 原始日志（末尾）----");
            foreach (var line in tail.TakeLast(80)) sb.AppendLine(line);
        }
        return sb.ToString();
    }
}

/// <summary>给链式配置用的小扩展（避免为了给 Button 挂事件写一长串对象初始化）。</summary>
internal static class FluentControlExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
