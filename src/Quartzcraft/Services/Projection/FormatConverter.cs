using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Quartzcraft.Services.Projection;

/// <summary>一次「格式升级 / 转换」的结果，直接可以打印给人看。</summary>
public sealed class ConversionReport
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string SourcePath { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public ProjectionFormat SourceFormat { get; set; }
    /// <summary>源文件的内部格式版本（Sponge 1/2/3、Litematica 5/6…）。</summary>
    public int SourceVersion { get; set; }
    /// <summary>源文件对应的「本程序格式版本」。</summary>
    public int SourceAppVersion { get; set; }
    /// <summary>升级目标「本程序格式版本」。</summary>
    public int TargetVersion { get; set; }
    /// <summary>目标实际写出的 Sponge 版本。</summary>
    public int TargetWireVersion { get; set; }
    public int SizeX { get; set; }
    public int SizeY { get; set; }
    public int SizeZ { get; set; }
    public long Volume { get; set; }
    public long BlockCount { get; set; }
    public long OutputBlockCount { get; set; }
    public int PaletteKinds { get; set; }
    public int OutputPaletteKinds { get; set; }
    public double ElapsedMs { get; set; }
    public List<KeyValuePair<string, int>> Unsupported { get; } = new();
    public List<string> Notes { get; } = new();

    public static string FormatName(ProjectionFormat format) => format switch
    {
        ProjectionFormat.Litematica => "Litematica",
        ProjectionFormat.Sponge => "Sponge",
        ProjectionFormat.Structure => "结构方块 .nbt",
        ProjectionFormat.Mcedit => "MCEdit .schematic",
        _ => "未知",
    };

    public string ToText()
    {
        var sb = new StringBuilder();
        if (!Ok)
        {
            sb.AppendLine("转换失败：" + (Error ?? "未知错误"));
            return sb.ToString();
        }

        sb.AppendLine($"源文件：{Path.GetFileName(SourcePath)}");
        sb.AppendLine($"格式：{FormatName(SourceFormat)} v{SourceVersion} · Breeze 投影 v{SourceAppVersion} → " +
                      $"Breeze 投影 v{TargetVersion}（Sponge v{TargetWireVersion}）");
        sb.AppendLine($"体积：{SizeX}×{SizeY}×{SizeZ} = {Volume:N0} 格");
        sb.AppendLine($"方块：{BlockCount:N0} 个（{PaletteKinds} 种），写回后读回 {OutputBlockCount:N0} 个（{OutputPaletteKinds} 种）" +
                      (OutputBlockCount == BlockCount ? " ✔ 一致" : " ✘ 不一致"));
        sb.AppendLine($"输出：{OutputPath}");
        sb.AppendLine($"耗时：{ElapsedMs:0} ms");

        if (Unsupported.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"跳过的方块（{Unsupported.Count} 种，已保留原名不会静默丢弃）：");
            foreach (var kv in Unsupported.OrderByDescending(kv => kv.Value))
                sb.AppendLine($"  · {kv.Key} × {kv.Value}");
        }
        else
        {
            sb.AppendLine("跳过的方块：无（全部方块都能映射）");
        }

        foreach (var note in Notes)
            sb.AppendLine("· " + note);
        return sb.ToString();
    }
}

/// <summary>
/// 投影格式统一与升级：.schematic / .schem(v1~v3) / .litematic(v5~v6) / 结构 .nbt
/// 全部先读成内部模型，再按目标版本写成 Sponge .schem，最后读回来校验方块数。
/// </summary>
public static class FormatConverter
{
    /// <summary>
    /// 把任意支持的投影读成内部模型，再以本程序当前格式（v2）另存为 Sponge .schem，最后读回校验。
    /// 旧版 Sponge v1/v2（以及 Litematica / 结构 / MCEdit）都会被升级到 v2。
    /// </summary>
    public static ConversionReport Convert(string sourcePath, string outputPath, int targetVersion = ProjectionFormatVersion.Current)
    {
        var sw = Stopwatch.StartNew();
        var report = new ConversionReport
        {
            SourcePath = sourcePath,
            OutputPath = outputPath,
            TargetVersion = Math.Clamp(targetVersion, ProjectionFormatVersion.Oldest, ProjectionFormatVersion.Current),
            TargetWireVersion = ProjectionFormatVersion.WireVersion(targetVersion),
        };

        try
        {
            var source = ProjectionLoader.Load(sourcePath);
            report.SourceFormat = source.Format;
            report.SourceVersion = source.FormatVersion;
            report.SourceAppVersion = ProjectionFormatVersion.Detect(source);
            report.SizeX = source.SizeX;
            report.SizeY = source.SizeY;
            report.SizeZ = source.SizeZ;
            report.Volume = (long)source.SizeX * source.SizeY * source.SizeZ;
            report.BlockCount = source.NonAirCount;
            report.PaletteKinds = source.Palette.Length;

            if (report.SourceAppVersion >= report.TargetVersion)
                report.Notes.Add($"源文件已经是 Breeze 投影 v{report.SourceAppVersion}，本次按 v{report.TargetVersion} 重新规范写一遍");

            foreach (var kv in source.Unsupported) report.Unsupported.Add(kv);

            // 调色板里剩下没被认出来的（比如别的模组方块）也算“跳过”，但名字保留
            foreach (var name in source.Palette)
            {
                var baseName = BlockShape.BaseName(name);
                if (baseName.StartsWith("unknown_", StringComparison.Ordinal) &&
                    !report.Unsupported.Any(kv => kv.Key.Contains(baseName, StringComparison.Ordinal)))
                {
                    var count = source.Counts.TryGetValue(baseName, out var n) ? n : 0;
                    report.Unsupported.Add(new KeyValuePair<string, int>(baseName, count));
                }
            }

            var emptyKinds = source.Palette
                .Where(n => BlockShape.Classify(n) == BlockKind.Empty)
                .Select(BlockShape.BaseName)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (emptyKinds.Count > 0)
                report.Notes.Add("这些方块不参与渲染，但数据会原样保留：" + string.Join("、", emptyKinds));

            SchemWriter.Write(source, outputPath, report.TargetWireVersion);

            var back = ProjectionLoader.Load(outputPath);
            report.OutputBlockCount = back.NonAirCount;
            report.OutputPaletteKinds = back.Palette.Length;

            if (back.NonAirCount != source.NonAirCount)
                report.Notes.Add($"读回方块数与源文件不一致（{back.NonAirCount} vs {source.NonAirCount}）");
            if (back.SizeX != source.SizeX || back.SizeY != source.SizeY || back.SizeZ != source.SizeZ)
                report.Notes.Add("读回尺寸与源文件不一致");

            report.Ok = true;
        }
        catch (Exception ex)
        {
            report.Ok = false;
            report.Error = ex.Message;
            Core.Log.Warn("Projection", "格式转换失败：" + ex);
        }

        sw.Stop();
        report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        return report;
    }
}
