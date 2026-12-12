using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>升级时要带走哪些内容。</summary>
public sealed class UpgradeOptions
{
    public bool Worlds { get; set; } = true;
    public bool Packs { get; set; } = true;
    public bool Config { get; set; } = true;
    public bool Mods { get; set; } = true;
}

/// <summary>迁移结果：报告正文 + 落盘路径 + 统计。</summary>
public sealed class UpgradeResult
{
    public List<string> Lines { get; } = new();
    public int CopiedFiles { get; set; }
    public int FailedFiles { get; set; }
    public int SkippedDirs { get; set; }
    public string ReportPath { get; set; } = "";

    public string Text => string.Join(Environment.NewLine, Lines);
}

/// <summary>
/// 实例升级时的数据迁移（对应 G07）。
/// 从对话框里抽出来单独成服务，好处是能脱离 UI 直接测试，也方便以后做命令行迁移。
/// 规则：只复制、不移动；目标同名文件以源为准覆盖；单个文件失败不中断整体迁移，记进报告。
/// </summary>
public static class InstanceUpgrader
{
    /// <summary>会被迁移的目录，按需勾选。</summary>
    public static IReadOnlyList<string> TargetDirs(UpgradeOptions opt)
    {
        var list = new List<string>();
        if (opt.Worlds) list.Add("saves");
        if (opt.Packs)
        {
            list.Add("resourcepacks");
            list.Add("shaderpacks");
        }
        if (opt.Config) list.Add("config");
        if (opt.Mods) list.Add("mods");
        return list;
    }

    /// <summary>会被迁移的散装文件（都在实例目录或游戏目录根上）。</summary>
    public static IReadOnlyList<string> TargetFiles(UpgradeOptions opt)
    {
        var list = new List<string>();
        if (opt.Config)
        {
            list.Add("options.txt");
            list.Add("optionsof.txt");
            list.Add("servers.dat");
        }
        return list;
    }

    /// <summary>执行迁移并写报告。dest 目录必须已经存在。</summary>
    public static UpgradeResult Migrate(McInstance source, McInstance dest, UpgradeOptions opt)
    {
        var result = new UpgradeResult();
        result.Lines.Add("Breeze Launcher 升级迁移报告");
        result.Lines.Add($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        result.Lines.Add($"来源实例：{source.DisplayName ?? source.Name}（{source.VersionId}）");
        result.Lines.Add($"目标实例：{dest.DisplayName ?? dest.Name}（{dest.VersionId}）");
        result.Lines.Add("");

        foreach (var sub in TargetDirs(opt))
            CopyDir(source, dest, sub, result);

        foreach (var file in TargetFiles(opt))
            CopyFile(source, dest, file, result);

        if (opt.Mods && result.Lines.Any(l => l.StartsWith("mods：已迁移", StringComparison.Ordinal) && !l.Contains(" 0 个")))
            result.Lines.Add($"模组：已复制到新实例。升级到 {dest.VersionId} 后请确认它们支持该版本，否则逐个禁用排查。");

        result.Lines.Add("");
        result.Lines.Add($"合计复制 {result.CopiedFiles} 个文件，失败 {result.FailedFiles} 个。");
        result.Lines.Add("完成。原实例保持原样，确认新实例可正常启动后可手动删除旧实例。");

        result.ReportPath = Path.Combine(dest.Dir, "升级迁移报告.txt");
        try
        {
            Directory.CreateDirectory(dest.Dir);
            File.WriteAllText(result.ReportPath, result.Text);
        }
        catch (Exception ex)
        {
            result.Lines.Add($"写报告失败：{ex.Message}");
        }
        return result;
    }

    private static void CopyDir(McInstance source, McInstance dest, string sub, UpgradeResult result)
    {
        var src = Path.Combine(source.Dir, sub);
        if (!Directory.Exists(src))
        {
            result.SkippedDirs++;
            result.Lines.Add($"{sub}：源实例没有该目录，跳过。");
            return;
        }

        var dst = Path.Combine(dest.Dir, sub);
        var count = 0;
        try
        {
            Directory.CreateDirectory(dst);
        }
        catch (Exception ex)
        {
            result.FailedFiles++;
            result.Lines.Add($"{sub}：无法创建目标目录（{ex.Message}）");
            return;
        }

        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
                count++;
            }
            catch (Exception ex)
            {
                result.FailedFiles++;
                result.Lines.Add($"{sub}\\{rel}：复制失败（{ex.Message}）");
            }
        }

        result.CopiedFiles += count;
        result.Lines.Add($"{sub}：已迁移 {count} 个文件。");
    }

    private static void CopyFile(McInstance source, McInstance dest, string fileName, UpgradeResult result)
    {
        var src = Path.Combine(source.Dir, fileName);
        if (!File.Exists(src)) src = Path.Combine(source.GameDir, fileName);
        if (!File.Exists(src))
        {
            result.Lines.Add($"{fileName}：未找到，跳过。");
            return;
        }
        try
        {
            File.Copy(src, Path.Combine(dest.Dir, fileName), true);
            result.CopiedFiles++;
            result.Lines.Add($"{fileName}：已迁移。");
        }
        catch (Exception ex)
        {
            result.FailedFiles++;
            result.Lines.Add($"{fileName}：迁移失败（{ex.Message}）");
        }
    }
}
