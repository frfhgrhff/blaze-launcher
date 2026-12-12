using Avalonia;
using Avalonia.Media;

namespace Quartzcraft.Styles;

/// <summary>
/// 设计刻度（design tokens）。
///
/// 为什么要引入这一层：
/// 之前界面上所有圆角、间距、阴影都是「就地手写数字」——
/// 圆角有 4/5/6/7/8/10/13/18/999 九种取值，内边距有 14 种，
/// 于是相邻控件的圆角差 1px、间距差 2px，整体看着「粗糙」但又说不出哪不对。
///
/// 参考 Modrinth App 的做法：用一套有限的刻度（4 的倍数为主），
/// 所有控件只从刻度里取值。视觉上立刻统一，改起来也只改一处。
///
/// 刻度选择：
///   · 圆角：4 / 8 / 12 / 16 / 全圆 —— 4 的倍数，和 34px 图标按钮比例协调
///   · 间距：2 / 4 / 8 / 12 / 16 / 24 / 32 —— 以 4 为基准，少量半档
///   · 字号：10.5 / 11.5 / 12.5 / 14 / 16 / 21 —— 每档差约 1-2px，层次清楚
/// </summary>
public static class Tokens
{
    // ---------------------------------------------------------------- 圆角

    /// <summary>小圆角：徽章、标签、小按钮。</summary>
    public const double RadiusXs = 4;

    /// <summary>常规圆角：输入框、小卡片。</summary>
    public const double RadiusSm = 8;

    /// <summary>卡片圆角：主要容器。</summary>
    public const double RadiusMd = 12;

    /// <summary>大圆角：弹窗、大面板。</summary>
    public const double RadiusLg = 16;

    /// <summary>全圆：胶囊、头像、图标按钮。</summary>
    public const double RadiusFull = 999;

    public static CornerRadius CornerXs => new(RadiusXs);
    public static CornerRadius CornerSm => new(RadiusSm);
    public static CornerRadius CornerMd => new(RadiusMd);
    public static CornerRadius CornerLg => new(RadiusLg);
    public static CornerRadius CornerFull => new(RadiusFull);

    // ---------------------------------------------------------------- 间距

    public const double Space2 = 2;
    public const double Space4 = 4;
    public const double Space8 = 8;
    public const double Space12 = 12;
    public const double Space16 = 16;
    public const double Space24 = 24;
    public const double Space32 = 32;

    // ---------------------------------------------------------------- 字号

    /// <summary>极小：辅助说明、时间戳。</summary>
    public const double FontXs = 10.5;

    /// <summary>小：次要信息、元数据。</summary>
    public const double FontSm = 11.5;

    /// <summary>正文：列表项、表单。</summary>
    public const double FontMd = 12.5;

    /// <summary>小标题：卡片标题。</summary>
    public const double FontLg = 14;

    /// <summary>标题：分区标题。</summary>
    public const double FontXl = 16;

    /// <summary>大标题：页面标题。</summary>
    public const double FontXxl = 21;

    // ---------------------------------------------------------------- 阴影

    /// <summary>
    /// 卡片投影。
    /// 深色主题下阴影太黑会显脏，所以用低透明度的黑 + 小偏移 + 大模糊，
    /// 只求「微微浮起」的层次感，不求明显投影。
    /// </summary>
    public static BoxShadows Card => new(BoxShadow.Parse("0 2 12 0 #26000000"));

    /// <summary>弹窗投影：比卡片更明显，因为它确实浮在内容之上。</summary>
    public static BoxShadows Dialog => new(BoxShadow.Parse("0 8 32 0 #40000000"));

    /// <summary>按钮悬停时的轻微浮起。</summary>
    public static BoxShadows ButtonHover => new(BoxShadow.Parse("0 1 4 0 #1F000000"));

    // ---------------------------------------------------------------- 动效

    /// <summary>微交互时长：悬停、按下。</summary>
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(120);

    /// <summary>常规过渡：颜色、透明度。</summary>
    public static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(160);

    /// <summary>较大位移：弹窗、页面切换。</summary>
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(240);

    // ---------------------------------------------------------------- 控件尺寸

    /// <summary>侧栏图标按钮边长。</summary>
    public const double RailButton = 36;

    /// <summary>标题栏按钮宽高。</summary>
    public const double CapButtonW = 38;
    public const double CapButtonH = 26;

    /// <summary>小按钮高度。</summary>
    public const double ButtonSmH = 28;

    /// <summary>常规按钮高度。</summary>
    public const double ButtonMdH = 34;

    /// <summary>输入框高度。</summary>
    public const double InputH = 32;
}
