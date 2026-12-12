using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Quartzcraft.Views.Controls;

namespace Quartzcraft.Services.Projection;

/// <summary>
/// 投影预览专项自检（QC_DEV=1 时用 --projtest &lt;目录&gt; 运行）：
/// 直接驱动真实的 ProjectionView3D 生成面，再断言「空列不画、单层补面、自动取景、v1→v2 升级」。
/// 不依赖截图，结论可以逐条贴进验收报告。
/// </summary>
public static class ProjectionSelfTest
{
    private static readonly StringBuilder Log = new();
    private static int _pass, _fail;

    public static string Run(string dir)
    {
        Directory.CreateDirectory(dir);
        _pass = _fail = 0;
        Log.Clear();
        Log.AppendLine("Breeze Launcher · 3D 投影预览自检");
        Log.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Log.AppendLine($"目录：{dir}");
        Log.AppendLine();

        Check("空列不生成几何（3×3 只填中间一列）", () => EmptyColumnTest());
        Check("真实方块占比 / 列高（含半砖 8/16）", () => ColumnHeightTest());
        Check("四周边界空列不画（5×5 只填内圈 3×3）", () => BorderTest(dir));
        Check("单层查看会补出顶/底面（不是空壳）", () => SliceCapTest(dir));
        Check("自动取景：内容宽高在视口 60%~92%", () => FitTest());
        Check("切层后重算取景距离", () => SliceFitTest());
        Check("投影格式 v1 → v2 升级（块数一致 + 读回）", () => UpgradeTest(dir));

        Log.AppendLine();
        Log.AppendLine($"汇总：通过 {_pass}，失败 {_fail}");

        var path = Path.Combine(dir, "投影预览自检.txt");
        File.WriteAllText(path, Log.ToString(), new UTF8Encoding(false));
        Core.Log.Info("SelfTest", $"投影预览自检完成：通过 {_pass}，失败 {_fail}，报告 {path}");
        return path;
    }

    private static void Check(string name, Func<string> body)
    {
        try
        {
            var detail = body();
            _pass++;
            Log.AppendLine($"[通过] {name}");
            foreach (var line in detail.Split('\n'))
                Log.AppendLine("       " + line);
        }
        catch (Exception ex)
        {
            _fail++;
            Log.AppendLine($"[失败] {name}");
            Log.AppendLine("       " + ex.Message);
        }
        Log.AppendLine();
    }

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    // ------------------------------------------------------------ 用例

    private static string EmptyColumnTest()
    {
        var proj = Make(3, 5, 3, "minecraft:stone");
        for (var y = 0; y <= 2; y++) Put(proj, 1, y, 1);
        proj.RebuildCounts();

        var view = new ProjectionView3D();
        view.SetProjection(proj, null);
        var owners = view.VisibleFaceOwners();
        var blocks = owners.Distinct().ToList();
        var columns = blocks.Select(b => (b.X, b.Z)).Distinct().ToList();

        Assert(proj.NonAirCount == 3, $"源数据应有 3 个方块，实际 {proj.NonAirCount}");
        Assert(columns.Count == 1, $"3×3 网格只填中间一列，可见列应为 1，实际 {columns.Count}");
        Assert(columns[0] == (1, 1), $"可见列应只有 (1,1)，实际 {string.Join("、", columns)}");
        Assert(blocks.Count == 3, $"可见方块应为 3 个（中间列 Y=0..2），实际 {blocks.Count}");
        Assert(owners.All(o => o.X == 1 && o.Z == 1), "出现了不属于中间列的几何面");
        Assert(view.VisibleColumnCount == 1, $"控件统计可见列 {view.VisibleColumnCount} ≠ 1");
        Assert(view.VisibleBlockCount == 3, $"控件统计可见方块 {view.VisibleBlockCount} ≠ 3");

        return $"3×3 网格里只有 1/9 列有数据；实际画出 {view.VisibleColumnCount} 列 / {view.VisibleBlockCount} 块 / {view.VisibleFaceCount} 个面。\n" +
               $"空白列 (0,0)、(2,2) 等 8 列没有任何面。";
    }

    private static string ColumnHeightTest()
    {
        var proj = Make(2, 3, 2, "minecraft:stone", "minecraft:oak_slab");
        Put(proj, 0, 0, 0, 1);
        Put(proj, 0, 1, 0, 2);           // 上半砖，只占 8/16
        Put(proj, 1, 0, 1, 1);
        Put(proj, 1, 1, 1, 1);
        Put(proj, 1, 2, 1, 1);           // 3 个整方块
        proj.RebuildCounts();

        Assert(proj.ColumnBlocks(0, 0) == 2, "列 (0,0) 方块数应为 2");
        Assert(proj.ColumnFill16(0, 0) == 24, $"列 (0,0) 实心高度应为 16+8=24，实际 {proj.ColumnFill16(0, 0)}");
        Assert(proj.ColumnBlocks(1, 1) == 3, "列 (1,1) 方块数应为 3");
        Assert(proj.ColumnFill16(1, 1) == 48, $"列 (1,1) 实心高度应为 3×16=48，实际 {proj.ColumnFill16(1, 1)}");
        Assert(proj.ColumnTop(1, 1) == 2, $"列 (1,1) 最高层应为 Y=2，实际 {proj.ColumnTop(1, 1)}");
        Assert(proj.ColumnBlocks(0, 1) == 0 && proj.ColumnFill16(0, 1) == 0, "空列应为 0 块 / 0 高");

        return $"列 (1,1)：3 块 → 高度 48/16；列 (0,0)：石+半砖 → 高度 24/16（不是统一 32）；空列 (0,1)：0。";
    }

    private static string BorderTest(string dir)
    {
        // 9 根彩色柱子，方便肉眼确认「只有中间 3×3 有方块，外圈空列一个格子都没有」
        string[] wools =
        {
            "minecraft:white_wool", "minecraft:orange_wool", "minecraft:magenta_wool",
            "minecraft:light_blue_wool", "minecraft:yellow_wool", "minecraft:lime_wool",
            "minecraft:pink_wool", "minecraft:gray_wool", "minecraft:purple_wool",
        };
        var proj = Make(5, 4, 5, wools);
        for (var y = 0; y <= 2; y++)
            for (var z = 1; z <= 3; z++)
                for (var x = 1; x <= 3; x++)
                    Put(proj, x, y, z, (ushort)((z - 1) * 3 + (x - 1) + 1));
        proj.RebuildCounts();

        var view = new ProjectionView3D();
        view.SetProjection(proj, null);
        var owners = view.VisibleFaceOwners().Distinct().ToList();

        Assert(proj.NonAirCount == 27, $"内圈 3×3×3 应为 27 块，实际 {proj.NonAirCount}");
        // 正中心那块六个面都被邻居挡住，不产生任何可见面，所以可见方块是 26 而不是 27
        Assert(owners.Count == 26, $"可见方块应为 26（正中心全被包住），实际 {owners.Count}");
        Assert(owners.All(o => o.X is >= 1 and <= 3 && o.Z is >= 1 and <= 3),
            "包围盒最外圈（x=0/4 或 z=0/4）出现了几何面");
        Assert(view.VisibleColumnCount == 9, $"可见列应为 9（内圈 3×3），实际 {view.VisibleColumnCount}");

        var png = Path.Combine(dir, "自检-边界空列预览.png");
        var schem = Path.Combine(dir, "自检-边界空列-v1.schem");
        // 故意写成旧版 v1：截图里能同时看到「Breeze 投影 v1」和可用的「升级到 v2」按钮
        SchemWriter.Write(proj, schem, 1);
        Snapshot(view, png, 900, 700);

        return $"5×5 网格、外圈全空：可见 {view.VisibleColumnCount} 列 / {view.VisibleBlockCount} 块，外圈 16 列完全没有几何。\n" +
               $"预览图：{png}\n投影文件：{schem}";
    }

    private static string SliceCapTest(string dir)
    {
        var proj = Make(5, 4, 5, "minecraft:stone");
        for (var y = 0; y <= 2; y++)
            for (var z = 1; z <= 3; z++)
                for (var x = 1; x <= 3; x++)
                    Put(proj, x, y, z);
        proj.RebuildCounts();

        var view = new ProjectionView3D();
        view.SetProjection(proj, null);
        view.ShowLayer(1);                       // 只显示中间层

        Assert(view.IsSliced && view.LayerFrom == 1 && view.LayerTo == 1, "分层状态未生效");
        Assert(view.VisibleBlockCount == 9, $"单层应只画 9 个方块，实际 {view.VisibleBlockCount}");
        Assert(view.VisibleLayerCount == 1, $"可见层数应为 1，实际 {view.VisibleLayerCount}");
        // 3×3 单层：四周 12 个侧面 + 9 个顶面 + 9 个底面 = 30 个面（顶/底靠分层补面）
        Assert(view.VisibleFaceCount == 30, $"单层可见面应为 30（12 侧面 + 9 顶 + 9 底），实际 {view.VisibleFaceCount}");

        var png = Path.Combine(dir, "自检-单层预览.png");
        Snapshot(view, png, 900, 700);

        return $"层 1 单独显示：{view.VisibleBlockCount} 块 / {view.VisibleFaceCount} 个面（含补出的顶面 9、底面 9）。\n" +
               $"预览图：{png}";
    }

    private static string FitTest()
    {
        var proj = Make(10, 10, 10, "minecraft:stone");
        for (var y = 0; y < 10; y++)
            for (var z = 0; z < 10; z++)
                for (var x = 0; x < 10; x++)
                    Put(proj, x, y, z);
        proj.RebuildCounts();

        var view = new ProjectionView3D();
        view.SetProjection(proj, null);
        view.Measure(new Size(1000, 1000));
        view.Arrange(new Rect(0, 0, 1000, 1000));
        view.AutoFit();

        var fit = CameraFit.Compute(0, 0, 0, 10, 10, 10, 0.72, 0.52, CameraFit.DefaultFov, 1000, 1000);
        const int w = 1000, h = 1000;
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (var i = 0; i < 8; i++)
        {
            var x = ((i & 1) == 0 ? 0 : 10) - 5.0;
            var y = ((i >> 1 & 1) == 0 ? 0 : 10) - 5.0;
            var z = ((i >> 2 & 1) == 0 ? 0 : 10) - 5.0;
            var cy = Math.Cos(0.72); var sy = Math.Sin(0.72);
            var cp = Math.Cos(0.52); var sp = Math.Sin(0.52);
            var x1 = x * cy + z * sy;
            var z1 = -x * sy + z * cy;
            var y1 = y * cp - z1 * sp;
            var sx = w / 2.0 + (x1 - fit.CenterOffsetX) * fit.Scale;
            var sy2 = h / 2.0 - (y1 - fit.CenterOffsetY) * fit.Scale;
            minX = Math.Min(minX, sx); maxX = Math.Max(maxX, sx);
            minY = Math.Min(minY, sy2); maxY = Math.Max(maxY, sy2);
        }

        var fw = (maxX - minX) / w;
        var fh = (maxY - minY) / h;
        Assert(fw <= 0.92 && fw >= 0.60, $"投影宽度占视口 {fw:P1}，应在 60%~92%");
        Assert(fh <= 0.92 && fh >= 0.60, $"投影高度占视口 {fh:P1}，应在 60%~92%");
        Assert(view.FitCoverage >= 0.60 && view.FitCoverage <= 0.92,
            $"控件 FitCoverage={view.FitCoverage:P1}，应在 60%~92%");

        return $"包围盒投影到 1000×1000 视口：宽 {fw:P1}、高 {fh:P1}（上限 92%、下限 60%）；控件 FitCoverage={view.FitCoverage:P1}。";
    }

    private static string SliceFitTest()
    {
        var proj = Make(4, 20, 4, "minecraft:stone");
        for (var y = 0; y < 20; y++)
            for (var z = 0; z < 4; z++)
                for (var x = 0; x < 4; x++)
                    Put(proj, x, y, z);
        proj.RebuildCounts();

        var view = new ProjectionView3D();
        view.SetProjection(proj, null);
        view.Measure(new Size(800, 800));
        view.Arrange(new Rect(0, 0, 800, 800));
        view.AutoFit();
        var all = view.FitDistance;
        view.ShowLayer(10);
        var one = view.FitDistance;

        Assert(all > 0 && one > 0, "取景距离应大于 0");
        Assert(one < all, $"单层取景距离应小于全部层（{one:0.##} vs {all:0.##}）");
        Assert(view.FitCoverage >= 0.60, $"单层拟合后占屏 {view.FitCoverage:P1} 应 ≥ 60%");

        return $"全部 20 层距离 {all:0.##} 格；切到第 10 层后重算为 {one:0.##} 格，占屏 {view.FitCoverage:P1}。";
    }

    private static string UpgradeTest(string dir)
    {
        var proj = Make(4, 2, 4, "minecraft:stone");
        for (var y = 0; y < 2; y++)
            for (var z = 0; z < 4; z++)
                for (var x = 0; x < 4; x++)
                    Put(proj, x, y, z);
        proj.RebuildCounts();
        Assert(proj.NonAirCount == 32, "测试投影应为 32 块");

        var src = Path.Combine(dir, "自检-旧版-v1.schem");
        var dst = Path.Combine(dir, "自检-升级-v2.schem");
        SchemWriter.Write(proj, src, 1);

        var v1 = ProjectionLoader.Load(src);
        Assert(v1.FormatVersion == 1, $"v1 文件读回 FormatVersion={v1.FormatVersion}，应为 1");
        Assert(ProjectionFormatVersion.Detect(v1) == 1, "v1 文件应被判定为 Breeze 投影 v1");
        Assert(v1.NonAirCount == 32, $"v1 读回 {v1.NonAirCount} 块，应为 32");

        var report = FormatConverter.Convert(src, dst);
        Assert(report.Ok, "转换失败：" + report.Error);
        Assert(report.SourceAppVersion == 1, $"升级前版本应为 v1，实际 v{report.SourceAppVersion}");
        Assert(report.TargetVersion == 2, $"升级目标应为 v2，实际 v{report.TargetVersion}");
        Assert(report.TargetWireVersion == 3, $"v2 应写成 Sponge v3，实际 v{report.TargetWireVersion}");
        Assert(report.BlockCount == 32, $"升级前块数应为 32，实际 {report.BlockCount}");
        Assert(report.OutputBlockCount == 32, $"读回块数应为 32，实际 {report.OutputBlockCount}");
        Assert(File.Exists(dst), "升级输出文件不存在");

        var v2 = ProjectionLoader.Load(dst);
        Assert(v2.FormatVersion == 3, $"v2 文件内部应为 Sponge v3，实际 v{v2.FormatVersion}");
        Assert(ProjectionFormatVersion.Detect(v2) == 2, "升级后的文件应被判定为 Breeze 投影 v2");
        Assert(v2.NonAirCount == 32, $"v2 读回 {v2.NonAirCount} 块，应为 32");

        return $"v1 → v2：{report.BlockCount} 块，读回 {report.OutputBlockCount} 块（一致）；\n" +
               $"保存到 {dst}\n" +
               $"（升级前 Breeze v{report.SourceAppVersion} / 升级后 Breeze v{report.TargetVersion} = Sponge v{report.TargetWireVersion}）";
    }

    // ------------------------------------------------------------ 工具

    private static Projection Make(int sx, int sy, int sz, params string[] palette) => new()
    {
        Name = "自检投影",
        SizeX = sx,
        SizeY = sy,
        SizeZ = sz,
        Palette = palette,
        Blocks = new ushort[sx * sy * sz],
    };

    private static void Put(Projection p, int x, int y, int z, ushort v = 1)
        => p.Blocks[p.Index(x, y, z)] = v;

    /// <summary>把控件按指定尺寸排版后离屏渲染成 PNG，作为肉眼可查的证据。</summary>
    private static void Snapshot(ProjectionView3D view, string path, int w, int h)
    {
        view.Measure(new Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.AutoFit();
        using var bmp = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        bmp.Render(view);
        bmp.Save(path);
    }
}
