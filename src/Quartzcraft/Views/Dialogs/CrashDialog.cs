using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// 启动失败 / 游戏崩溃的说明窗口。
/// 目的：把 Java 的一整屏堆栈换成“发生了什么 + 该怎么办”，原始输出折叠在下面备查。
/// </summary>
public sealed class CrashDialog : DialogBase
{
    private readonly string _clipboardText;
    private readonly string _gameDir;

    // 从 Java 输出里抓「xxx.json (拒绝访问)」这类路径。游戏崩在哪个配置文件上，
    // 修复按钮就针对哪个文件，比笼统地让用户「以管理员身份运行」精确得多。
    private static readonly System.Text.RegularExpressions.Regex DeniedPath =
        new(@"(?<p>[A-Za-z]:\\[^\r\n""“”<>|*?]+?\.(?:json|toml|cfg|txt|properties|ya?ml|dat|nbt|conf|log))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private CrashDialog(string title, string subtitle, LaunchDiagnosis diagnosis, IReadOnlyList<string> output, string gameDir)
        : base(title, subtitle, 620)
    {
        _clipboardText = BuildClipboardText(diagnosis, output);
        _gameDir = gameDir;

        Body.Children.Add(BuildHeadline(diagnosis));

        if (diagnosis.Advice.Count > 0)
        {
            Body.Children.Add(SectionTitle("可以这样处理"));
            var list = new StackPanel { Spacing = 8 };
            for (var i = 0; i < diagnosis.Advice.Count; i++)
                list.Children.Add(BuildAdviceRow(i + 1, diagnosis.Advice[i]));
            Body.Children.Add(list);
        }

        if (!string.IsNullOrEmpty(diagnosis.CrashReport))
        {
            var report = diagnosis.CrashReport!;
            var link = Ui.Button("打开崩溃报告", _ => App.OpenUrl(report), false, Ui.Icon(Ico.External, 14));
            link.HorizontalAlignment = HorizontalAlignment.Left;
            Body.Children.Add(link);
        }

        if (output.Count > 0)
            Body.Children.Add(BuildRawOutput(output));

        AddFooter("复制错误信息", async () =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            {
                await cb.SetTextAsync(_clipboardText);
                SetStatus("已复制到剪贴板");
            }
        });

        AddFooter("打开日志目录", () =>
        {
            App.OpenUrl(Paths.LogsDir);
            return Task.CompletedTask;
        });

        if (Directory.Exists(_gameDir))
        {
            AddFooter("打开游戏目录", () =>
            {
                App.OpenUrl(_gameDir);
                return Task.CompletedTask;
            });
        }

        // 「拒绝访问」是可自动修的：接管所有权 + 重置 ACL 之后，模组就能重写配置文件。
        // 优先修输出里点名的文件；没点名时按诊断结论整目录修一遍。
        var denied = FindDeniedFiles(output);
        if (denied.Count > 0)
        {
            AddFooter($"修复 {denied.Count} 个文件权限", async () =>
            {
                SetStatus("正在接管所有权并重新授权…");
                var fixedCount = await Task.Run(() => denied.Count(FsGuard.TryFixFile));
                if (fixedCount == denied.Count)
                {
                    SetStatus("文件权限已修复，重新启动游戏试试");
                    Toast.Show(this, "文件权限已修复", ToastKind.Success, 4000);
                }
                else
                {
                    SetStatus($"修复 {fixedCount}/{denied.Count}，仍失败请以管理员身份运行启动器");
                }
            });
        }
        else if (diagnosis.Permission && Directory.Exists(_gameDir))
        {
            AddFooter("修复目录权限", async () =>
            {
                SetStatus("正在修复游戏目录权限…");
                var ok = await Task.Run(() => FsGuard.TryGrant(_gameDir));
                SetStatus(ok ? "目录权限已修复，重新启动游戏试试" : "修复失败，请以管理员身份运行启动器");
            });
        }

        AddFooter("知道了", () =>
        {
            Close();
            return Task.CompletedTask;
        }, primary: true);
    }

    public static Task ShowAsync(Window owner, McInstance instance, LaunchDiagnosis diagnosis, IReadOnlyList<string> output)
    {
        var name = instance.DisplayName ?? instance.Name;
        var subtitle = string.IsNullOrEmpty(instance.VersionId) ? name : $"{name}（{instance.VersionId}）";
        var dialog = new CrashDialog(diagnosis.Title, subtitle, diagnosis, output, instance.GameDir);
        return dialog.ShowDialog(owner);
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
        var name = instance.DisplayName ?? instance.Name;
        var dialog = new CrashDialog("启动失败", name, diagnosis, Array.Empty<string>(), instance.GameDir);
        return dialog.ShowDialog(owner);
    }

    // ---------------------------------------------------------------- 构建

    /// <summary>仅供界面截图自查：用真实的 Fabric 权限报错构造一个示例。</summary>
    internal static CrashDialog CreateSample(McInstance? instance)
    {
        var lines = new[]
        {
            "[20:00:22] [INFO] [FabricLoader/GameProvider]: Loading Minecraft 1.21.11 with Fabric Loader 0.19.3",
            "[20:00:22] [INFO] [FabricLoader/GameRemap]: Fabric is preparing JARs on first launch, this may take a few seconds...",
            "[20:00:22] [ERROR] [FabricLoader/]: Uncaught exception in thread \"main\"",
            "java.lang.RuntimeException: error remapping game jars [.minecraft\\versions\\1.21.11-Fabric\\1.21.11-Fabric.jar]",
            "\tat net.fabricmc.loader.impl.game.GameProviderHelper.deobfuscate(GameProviderHelper.java:301)",
            "Caused by: java.nio.file.AccessDeniedException: .minecraft\\.fabric",
            "\tat java.base/sun.nio.fs.WindowsException.translateToIOException(WindowsException.java:89)",
            "\tat java.base/java.nio.file.Files.createDirectories(Files.java:720)",
        };
        var diagnosis = LaunchDiagnostics.Analyze(lines, 1);
        var name = instance?.DisplayName ?? instance?.Name ?? "1.21.11-Fabric";
        return new CrashDialog(diagnosis.Title, name, diagnosis, lines, instance?.GameDir ?? "");
    }

    /// <summary>扫描输出里的权限拒绝行，提取真实存在的文件路径（去重、限量）。</summary>
    private static List<string> FindDeniedFiles(IReadOnlyList<string> output)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var limit = 24;

        foreach (var line in output)
        {
            if (found.Count >= limit) break;
            if (line.IndexOf("拒绝访问", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("AccessDenied", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("Access is denied", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("PermissionDenied", StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            foreach (System.Text.RegularExpressions.Match m in DeniedPath.Matches(line))
            {
                var path = m.Groups["p"].Value.Trim();
                if (path.Length < 5 || !seen.Add(path)) continue;
                try
                {
                    if (File.Exists(path) || Directory.Exists(path)) found.Add(path);
                }
                catch { }
                if (found.Count >= limit) break;
            }
        }
        return found;
    }

    private static Control BuildHeadline(LaunchDiagnosis diagnosis)
    {
        var title = new TextBlock
        {
            Text = diagnosis.Summary,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Ui.Res("TextPrimaryBrush"),
        };

        var tag = Ui.Pill(diagnosis.Permission ? "权限 / 环境" : "运行错误",
                          diagnosis.Permission ? "DangerBrush" : "WarningBrush",
                          "Panel2Brush");

        var head = new StackPanel { Spacing = 8 };
        head.Children.Add(tag);
        head.Children.Add(title);
        return new Border
        {
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res(diagnosis.Permission ? "DangerBrush" : "WarningBrush"),
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12),
            Child = head,
        };
    }

    private static Control BuildAdviceRow(int index, string text)
    {
        var badge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Res("Panel2Brush"),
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
        };

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left,
            Margin = new Thickness(10, 1, 0, 0),
        };

        // 用 Grid 而不是横向 StackPanel：StackPanel 不给子元素约束宽度，长句会被直接裁掉
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        row.Children.Add(badge);
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    private static Control BuildRawOutput(IReadOnlyList<string> output)
    {
        var tail = output.Count > 40 ? output.Skip(output.Count - 40).ToList() : output.ToList();
        var box = LogBox(180);
        box.Text = string.Join(Environment.NewLine, tail);

        return new Expander
        {
            Header = new TextBlock
            {
                Text = $"原始输出（最后 {tail.Count} 行）",
                FontSize = 12,
                Foreground = Ui.Res("TextSecondaryBrush"),
            },
            IsExpanded = false,
            Content = box,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 0),
        };
    }

    private static string BuildClipboardText(LaunchDiagnosis diagnosis, IReadOnlyList<string> output)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"【{diagnosis.Title}】{diagnosis.Summary}");
        if (diagnosis.Advice.Count > 0)
        {
            sb.AppendLine("建议：");
            foreach (var a in diagnosis.Advice) sb.AppendLine("  - " + a);
        }
        if (!string.IsNullOrEmpty(diagnosis.CrashReport))
            sb.AppendLine("崩溃报告：" + diagnosis.CrashReport);
        if (output.Count > 0)
        {
            sb.AppendLine("---- 输出 ----");
            foreach (var line in output.TakeLast(80)) sb.AppendLine(line);
        }
        return sb.ToString();
    }
}
