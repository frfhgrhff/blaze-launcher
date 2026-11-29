using System;

namespace Quartzcraft.Services.Projection;

/// <summary>一次自动取景算出来的结果（纯数据，方便自检直接打印）。</summary>
public readonly struct CameraFitResult
{
    /// <summary>相机到包围盒中心的距离（格）。正交投影实际只用 Scale，Distance 用于说明 / 近裁剪。</summary>
    public double Distance { get; init; }
    /// <summary>每 1 格在视口高度上占多少像素（已乘以留边系数）。</summary>
    public double Scale { get; init; }
    /// <summary>投影后包围盒中心相对“世界中心”的偏移（相机空间，格）。渲染时要减掉它，内容才会真正居中。</summary>
    public double CenterOffsetX { get; init; }
    public double CenterOffsetY { get; init; }
    public double HalfWidth { get; init; }
    public double HalfHeight { get; init; }
    /// <summary>内容占视口的比例（0.84 = 两侧各留 8%）。</summary>
    public double CoverageX { get; init; }
    public double CoverageY { get; init; }
}

/// <summary>
/// 自动取景：按包围盒 + 相机 FOV + 视口宽高比算「刚好塞满、四边各留 8%」的相机距离与缩放。
///
/// 关键点：旋转后包围盒在屏幕上的外接矩形，中心并不等于世界中心的投影
/// （斜着看一个长方体时上下不对称），所以除了距离还要算一个居中偏移，
/// 否则内容会偏下、还会显得特别小 —— 这就是改造前预览只占半屏、偏到下方的原因。
/// </summary>
public static class CameraFit
{
    /// <summary>和 Minecraft 差不多的竖直视角。</summary>
    public const double DefaultFov = 70.0;
    public const double DefaultMargin = 0.08;

    public static CameraFitResult Compute(double minX, double minY, double minZ,
        double maxX, double maxY, double maxZ,
        double yaw, double pitch, double fovDeg, double viewW, double viewH,
        double margin = DefaultMargin)
    {
        if (viewW < 1) viewW = 1;
        if (viewH < 1) viewH = 1;
        margin = Math.Clamp(margin, 0, 0.45);

        var cy = Math.Cos(yaw);
        var sy = Math.Sin(yaw);
        var cp = Math.Cos(pitch);
        var sp = Math.Sin(pitch);

        // 渲染器用的是「相对包围盒中心」的坐标，这里也先平移到中心，
        // 算出来的 CenterOffset 才能直接拿来当屏幕偏移用。
        var cx0 = (minX + maxX) * 0.5;
        var cy0 = (minY + maxY) * 0.5;
        var cz0 = (minZ + maxZ) * 0.5;

        double minU = double.MaxValue, maxU = double.MinValue;
        double minV = double.MaxValue, maxV = double.MinValue;

        // 和渲染器完全相同的旋转（正交投影下这就是屏幕坐标）
        for (var i = 0; i < 8; i++)
        {
            var x = ((i & 1) == 0 ? minX : maxX) - cx0;
            var y = ((i & 2) == 0 ? minY : maxY) - cy0;
            var z = ((i & 4) == 0 ? minZ : maxZ) - cz0;

            var x1 = x * cy + z * sy;
            var z1 = -x * sy + z * cy;
            var y1 = y * cp - z1 * sp;

            if (x1 < minU) minU = x1;
            if (x1 > maxU) maxU = x1;
            if (y1 < minV) minV = y1;
            if (y1 > maxV) maxV = y1;
        }

        var halfW = Math.Max(1e-6, (maxU - minU) * 0.5);
        var halfH = Math.Max(1e-6, (maxV - minV) * 0.5);
        var centerU = (minU + maxU) * 0.5;
        var centerV = (minV + maxV) * 0.5;

        var tanHalf = Math.Tan(Math.Clamp(fovDeg, 20, 120) * Math.PI / 360.0);
        var aspect = viewW / viewH;
        var keep = Math.Max(0.05, 1 - 2 * margin);

        // 竖直方向与水平方向各自需要的距离，取更大的那个（谁先顶到边就按谁算）
        var distV = halfH / (tanHalf * keep);
        var distH = halfW / (tanHalf * aspect * keep);
        var distance = Math.Max(0.5, Math.Max(distV, distH));

        var scale = viewH * 0.5 / (distance * tanHalf);
        var coverageX = 2 * halfW * scale / viewW;
        var coverageY = 2 * halfH * scale / viewH;

        return new CameraFitResult
        {
            Distance = distance,
            Scale = scale,
            CenterOffsetX = centerU,
            CenterOffsetY = centerV,
            HalfWidth = halfW,
            HalfHeight = halfH,
            CoverageX = coverageX,
            CoverageY = coverageY,
        };
    }
}
