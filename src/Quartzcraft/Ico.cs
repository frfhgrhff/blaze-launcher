using System;
using System.Globalization;
using System.Text;

namespace Quartzcraft;

/// <summary>界面用的内联图标路径（24×24 线性图标）。</summary>
public static class Ico
{
    // ---- 导航与通用
    public const string Home = "M3.5 10.4 12 3.2l8.5 7.2M5.6 9.2V20h12.8V9.2M9.4 20v-5.6h5.2V20";
    public const string Library = "M4 4.5h6v6H4v-6Zm0 9h6v6H4v-6Zm10-9h6v6h-6v-6Zm0 9h6v6h-6v-6Z";
    public const string Download = "M12 3v11.2m0 0 4.2-4.2M12 14.2 7.8 10M4 19.5h16";
    public const string Server = "M3.5 4.5h17v5.8h-17V4.5Zm0 9.2h17v5.8h-17v-5.8Zm3 1.9h.01M6.5 6.4h.01M18 6.4h.01";
    public const string Link = "M10.6 13.4a1 1 0 0 1 0-1.4 4 4 0 0 0 5.7-5.7 4 4 0 0 0-5.7 0l-1.4 1.4-1.4-1.4L9.2 4.9a6 6 0 1 1 8.5 8.5l-1.4 1.4a1 1 0 0 1-1.4 0l-4.3-1.4Zm-4.9 6a1 1 0 0 1 0-1.4l1.4-1.4 1.4 1.4-1.4 1.4a1 1 0 0 1-1.4 0Z";
    public const string Discover = "M12 2a7 7 0 0 0-7 7c0 5.2 7 13 7 13s7-7.8 7-13a7 7 0 0 0-7-7Zm0 9.5A2.5 2.5 0 1 1 12 6.5a2.5 2.5 0 0 1 0 5Z";
    /// <summary>齿轮：程序生成的正八角齿形，保证左右完全对称（手写的贝塞尔路径很容易画歪）。</summary>
    public static readonly string Settings = BuildGear();
    public const string Play = "M8 5.1v13.8a1 1 0 0 0 1.5.9l11-6.9a1 1 0 0 0 0-1.8l-11-6.9A1 1 0 0 0 8 5.1Z";
    public const string Stop = "M6 6h12a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2Z";
    public const string Pause = "M8 5h3v14H8V5Zm5 0h3v14h-3V5Z";

    // ---- 窗口按钮：几何全部按 24×24 网格算出来，保证横平竖直、三个图标视觉重量一致
    public static readonly string WinMin = "M7.4 11.2h9.2a.8.8 0 0 1 0 1.6H7.4a.8.8 0 0 1 0-1.6Z";
    public static readonly string WinMax = BuildSquare(false);
    public static readonly string WinRestore = BuildSquare(true);
    public static readonly string WinClose = BuildCross();

    // ---- 导航与功能（24x24）
    public const string Monitor = "M3 4h18a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1Zm1 2v9h16V6H4Zm6 12h4v2h3v2H7v-2h3v-2Z";
    public const string Shirt = "M16.2 3 21 5.6l-2.3 4.2-2.1-1v11.7H7.4V8.8l-2.1 1L3 5.6 7.8 3a4.2 4.2 0 0 0 8.4 0Z";
    public const string Calendar = "M7 2v2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V6a2 2 0 0 0-2-2h-2V2h-2v2H9V2H7Zm12 8H5v10h14V10Z";
    public const string Cart = "M2 3h2.6l1 2H21l-2.8 9.4H7.5L6.4 7.2 6 5H2V3Zm5.9 4 .9 5.4h8.1L18.2 7H7.9ZM8 19a2 2 0 1 1 0 4 2 2 0 0 1 0-4Zm9 0a2 2 0 1 1 0 4 2 2 0 0 1 0-4Z";
    public const string Robot = "M10 2h4v2h-4V2ZM6 6h12a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2Zm1.5 4a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3Zm9 0a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3ZM8 15h8v2H8v-2Z";
    public const string TaskList = "M4 4h3v3H4V4Zm5 1h11v2H9V5ZM4 10h3v3H4v-3Zm5 1h11v2H9v-2ZM4 16h3v3H4v-3Zm5 1h11v2H9v-2Z";
    public const string Add = "M11 4h2v7h7v2h-7v7h-2v-7H4v-2h7V4Z";

    // ---- 资源类型
    public const string Map = "M9 3.2 3.6 5.4a1 1 0 0 0-.6.9v13.1c0 .7.7 1.2 1.4.9L9 18.2l6 2.6 5.4-2.2a1 1 0 0 0 .6-.9V4.6c0-.7-.7-1.2-1.4-.9L15 5.8 9 3.2Zm1 2.4 4 1.7v9.5l-4-1.7V5.6Zm6 1.4 3-1.2v9.5l-3 1.2V7Z";
    public const string Projector = "M4 5h16a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1h-6.4l2.2 3.6-1.7 1L11.6 16h-.9l-2.5 4.6-1.7-1L8.7 16H4a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1Zm1 2v7h14V7H5Zm2 1.5h4v1.6H7V8.5Zm0 2.8h7v1.6H7v-1.6Z";
    public const string Package = "M12 2 2.6 6.6v10.8L12 22l9.4-4.6V6.6L12 2Zm0 2.3 6.6 3.2L12 10.8 5.4 7.5 12 4.3ZM4.6 9.2l6.2 3v6.9l-6.2-3V9.2Zm12.8 0v6.9l-6.2 3v-6.9l6.2-3Z";
    public const string Drag = "M12 2.2 8.4 5.8 9.8 7.2 11 6v3.2H7.8L9.2 8 7.8 6.6 4.2 10.2l3.6 3.6 1.4-1.4-1.4-1.2H11v3.2l-1.2-1.4-1.4 1.4 3.6 3.6 3.6-3.6-1.4-1.4-1.2 1.4V13h3.2l-1.4 1.4 1.4 1.4 3.6-3.6-3.6-3.6-1.4 1.4L16.2 11H13V7.8l1.2 1.4 1.4-1.4L12 2.2Z";
    public const string Search = "M10.5 3a7.5 7.5 0 0 1 5.9 12.1l4.3 4.3-1.4 1.4-4.3-4.3A7.5 7.5 0 1 1 10.5 3Zm0 2a5.5 5.5 0 1 0 0 11 5.5 5.5 0 0 0 0-11Z";

    // ---- 实例
    public const string Cube = "M12 2 3 7v10l9 5 9-5V7l-9-5Zm0 2.3 6.8 3.8L12 11.9 5.2 8.1 12 4.3ZM5 9.8l6 3.3v6.6l-6-3.3V9.8Zm8 9.9v-6.6l6-3.3v6.6l-6 3.3Z";
    public const string Folder = "M3 5h6.2l2 2H21a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1Z";
    public const string Plus = "M11 4h2v7h7v2h-7v7h-2v-7H4v-2h7V4Z";
    public const string Refresh = "M12 4a8 8 0 0 1 7.4 5H16v2h6V5h-2v1.9A10 10 0 0 0 12 2C6.5 2 2 6.5 2 12h2a8 8 0 0 1 8-8Zm0 16a8 8 0 0 1-7.4-5H8v-2H2v6h2v-1.9A10 10 0 0 0 12 22c5.5 0 10-4.5 10-10h-2a8 8 0 0 1-8 8Z";
    public const string Check = "M9.1 17.3 4.4 12.6l-1.4 1.4 6.1 6.1L21 8.2l-1.4-1.4-10.5 10.5Z";
    public const string Close = "M18.3 5.7 12 12l6.3 6.3-1.4 1.4L10.6 13.4 5.7 18.3 4.3 16.9 10.6 10.6 4.3 4.3 5.7 2.9 12 9.2l4.9-4.9 1.4 1.4Z";
    public const string Trash = "M9 3h6l1 2h4v2H4V5h4l1-2Zm-3 6h12l-1 12H7L6 9Z";
    public const string Edit = "M14.1 3.9 20.1 9.9 9 20.9H3v-6L14.1 3.9Zm1.4 1.4L5 15.8v3.1h3.1L18.6 8.4 15.5 5.3Z";
    public const string Copy = "M8 2h11a1 1 0 0 1 1 1v13h-2V4H8V2ZM4 6h11a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1Zm1 2v12h9V8H5Z";
    public const string Star = "M12 2.5 15 9l7.1.9-5.2 4.8 1.4 7L12 18.2 5.7 21.7l1.4-7L1.9 9.9 9 9l3-6.5Z";
    public const string Heart = "M12 21s-8-5.1-8-10.4A4.9 4.9 0 0 1 12 7a4.9 4.9 0 0 1 8 3.6C20 15.9 12 21 12 21Z";

    // ---- 实例子页
    public const string Globe = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm7.9 9h-3.5a15.6 15.6 0 0 0-2-6.6A8 8 0 0 1 19.9 11ZM12 4.2c1 1.4 2 3.9 2.4 6.8H9.6C10 8.1 11 5.6 12 4.2ZM8 4.4A15.6 15.6 0 0 0 6 11H4.1a8 8 0 0 1 3.9-6.6ZM4.1 13H6a15.6 15.6 0 0 0 2 6.6A8 8 0 0 1 4.1 13ZM12 19.8c-1-1.4-2-3.9-2.4-6.8h4.8c-.4 2.9-1.4 5.4-2.4 6.8Zm3.9-.2a15.6 15.6 0 0 0 2-6.6h1.9a8 8 0 0 1-3.9 6.6Z";
    public const string Image = "M3 4h18a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1Zm1 2v12h16V6H4Zm3 2.5A1.75 1.75 0 1 1 7 12a1.75 1.75 0 0 1 0-3.5ZM5 17l4.5-5 3 3.2L16 11l4 6H5Z";
    public const string Layers = "M12 2 2 7.5 12 13l10-5.5L12 2Zm0 2.3 6.6 3.6L12 11.5 5.4 7.9 12 4.3ZM2 12.5l10 5.5 10-5.5v2.2l-10 5.5-10-5.5v-2.2Z";
    public const string Sparkle = "M12 2l1.8 5.2L19 9l-5.2 1.8L12 16l-1.8-5.2L5 9l5.2-1.8L12 2Zm6 12 .9 2.6L21.5 18l-2.6.9L18 21.5l-.9-2.6-2.6-.9 2.6-.9L18 14Z";
    public const string Console = "M3 4h18v14H3V4Zm2 2v10h14V6H5Zm1.5 1.5h5v1.5h-5V7.5Zm0 3h8v1.5h-8v-1.5Zm0 3h3v1.5h-3v-1.5Z";
    public const string Mod = "M4 3h7v4a2 2 0 1 0 2 0V3h7v7h-4a2 2 0 1 0 0 4h4v7H4v-7h4a2 2 0 1 0 0-4H4V3Z";
    public const string Camera = "M9 3h6l1.5 2H21a1 1 0 0 1 1 1v13a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1h4.5L9 3Zm3 5a5 5 0 1 0 0 10 5 5 0 0 0 0-10Zm0 2a3 3 0 1 1 0 6 3 3 0 0 1 0-6Z";
    public const string Puzzle = "M10 2h4v3a2 2 0 1 1 0 4v2h4a2 2 0 1 1 0 4h-4v2a2 2 0 1 1 0 4v1h-4v-1a2 2 0 1 1 0-4v-2H6a2 2 0 1 1 0-4h4V9a2 2 0 1 1 0-4V2Z";
    public const string Trend = "M3.5 17.5 9 12l4 4 7.5-7.5v4h2V4h-6v2h4L14 12.5l-4-4L3.5 15l1.4 1.4Z";
    public const string Clock = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm0 2a8 8 0 1 1 0 16 8 8 0 0 1 0-16Zm-1 3v6l5 3 1-1.7-4-2.3V7h-2Z";
    public const string Memory = "M7 3h10v2H7V3ZM3 7h18v10H3V7Zm2 2v6h14V9H5Zm2 1.5h3V13H7v-2.5Zm5 0h3V13h-3v-2.5ZM7 19h10v2H7v-2Z";
    public const string Users = "M9 11a4 4 0 1 1 0-8 4 4 0 0 1 0 8Zm0 2c4 0 7 2 7 4.5V20H2v-2.5C2 15 5 13 9 13Zm8-2a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7Zm0 2c1.2 0 2.3.2 3.2.6 1.8.8 2.8 2.1 2.8 3.9V20h-6.5v-2.5c0-1.4-.6-2.6-1.7-3.5.7-.1 1.4-.2 2.2-.2Z";
    public const string Shield = "M12 2 3 5.5v6c0 5 3.8 9.3 9 10.5 5.2-1.2 9-5.5 9-10.5v-6L12 2Zm0 2.2 7 2.8v4.5c0 3.9-2.8 7.3-7 8.4-4.2-1.1-7-4.5-7-8.4V7L12 4.2Zm-1.1 10 4.2-4.2-1.4-1.4-3.5 3.5-1.3-1.3-1.4 1.4 2.7 2.7.7.7Z";
    public const string Bell = "M12 2a6 6 0 0 1 6 6v4.5l2 3.5H4l2-3.5V8a6 6 0 0 1 6-6Zm0 18a3 3 0 0 1-3-3h6a3 3 0 0 1-3 3Z";
    public const string More = "M6 10a2 2 0 1 0 0 4 2 2 0 0 0 0-4Zm6 0a2 2 0 1 0 0 4 2 2 0 0 0 0-4Zm6 0a2 2 0 1 0 0 4 2 2 0 0 0 0-4Z";
    public const string ChevronLeft = "M15.4 5.4 8.8 12l6.6 6.6 1.4-1.4L11.6 12l5.2-5.2-1.4-1.4Z";
    public const string ChevronRight = "M8.6 5.4 15.2 12l-6.6 6.6L7.2 17.2 12.4 12 7.2 6.8l1.4-1.4Z";
    public const string Info = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm0 2a8 8 0 1 1 0 16 8 8 0 0 1 0-16Zm-1 3v2h2V7h-2Zm0 3v7h2v-7h-2Z";
    public const string Warn = "M12 2 23 21H1L12 2Zm-1 6v7h2V8h-2Zm0 9v2h2v-2h-2Z";
    public const string Upload = "M12 3l6 6-1.4 1.4L13 6.8V17h-2V6.8L7.4 10.4 6 9l6-6ZM4 19h16v2H4v-2Z";
    public const string Java = "M9 20.5c-3.2.9-.8 2.5 2.2 2.5 2.4 0 4.3-.6 4.3-.6s-.7 1-3.9 1.2c-3.5.2-5.9-.7-5.9-1.7 0-.9 1.3-1.5 3.3-1.4Zm-1.6-3c-2.4.6-.8 2 1.4 2 1.6.1 2.8-.4 2.8-.4s-.6.9-3.1 1c-2.9.2-4.9-.6-4.9-1.5 0-.8 1.3-1.2 3.8-1.1Zm5.1-11.8c-1.7 1.4-.4 2.6.1 3.9.4 1 .1 1.9-1 2.6 1.3-.3 2.3-1 2.6-2 .4-1.5-.3-2.4-.7-3.3-.4-.9-.6-1.5-1-1.2ZM12.6 1S15.9 3.7 14 6.9c-1.5 2.4-3.7 4-3.7 6.2 0 1.9 1.7 3 1.7 3s-2.4-.8-3.2-2.6c-1.1-2.8 1.6-4.6 3-6.4 1.4-1.9 1.3-3.6 1.3-3.6S13.3 2 12.6 1Z";
    public const string Power = "M11 2h2v9h-2V2ZM12 22a9 9 0 0 1-5.6-16l1.4 1.4A7 7 0 1 0 18.2 7.4L19.6 6A9 9 0 0 1 12 22Z";
    public const string Box = "M3 6.5 12 2l9 4.5v11L12 22l-9-4.5v-11Zm2.2.1v9.6l6 3v-9.6l-6-3ZM13.8 20.2l6-3V7.6l-6 3v9.6Z";
    public const string External = "M14 3h7v7h-2V6.4l-8.3 8.3-1.4-1.4L17.6 5H14V3ZM5 5h6v2H7v10h10v-4h2v6H5V5Z";

    // ---- Breeze 新增模块
    /// <summary>安装版本：圆圈里一个加号。</summary>
    /// <summary>「安装版本」用的加号：两条线段，不带外圈。</summary>
    /// 早先是「圆环 + 加号」，小尺寸下看着像按钮套了个圈；现在是干净的 + 字形。
    public const string Install = "M11 4h2v7h7v2h-7v7h-2v-7H4v-2h7V4Z";
    /// <summary>种子地图：指南针 + 地形折线。</summary>
    public const string SeedMap = "M12 2.4a9.6 9.6 0 1 0 0 19.2 9.6 9.6 0 0 0 0-19.2Zm2.8 6.8-1.7 4.1-4.1 1.7 1.7-4.1 4.1-1.7ZM3.2 12h2.1m13.4 0h2.1M12 3.2v2.1m0 13.4v2.1";
    /// <summary>假人 BOT：机器人头 + 天线。</summary>
    public const string Bot = "M9.2 2.8h5.6v2.1H9.2V2.8ZM12 4.9v2.3M6.6 7.2h10.8a2 2 0 0 1 2 2v9.6a2 2 0 0 1-2 2H6.6a2 2 0 0 1-2-2V9.2a2 2 0 0 1 2-2Zm2 3.6h.01m6.8 0h.01M8.4 15.6h7.2";
    /// <summary>调色盘。</summary>
    public const string Palette = "M12 3a9 9 0 0 0 0 18h1.6a2.1 2.1 0 0 0 1.3-3.7 1.7 1.7 0 0 1 1.1-3h2.3A2.7 2.7 0 0 0 21 11.6 8.9 8.9 0 0 0 12 3ZM7.6 8.2h.01m-.9 4.4h.01m3.3-5h.01m4.9.1h.01";
    /// <summary>画笔（皮肤编辑器）。</summary>
    public const string Brush = "M4 20.2c2.6.3 4.3-.8 5.2-3.3l-.9-1.2-1.5-.7c-2.4 1-3.4 2.7-2.8 5.2ZM8.6 15.2 17.9 5.9a2 2 0 0 1 2.8 0l.4.4a2 2 0 0 1 0 2.8l-9.3 9.3";
    /// <summary>橡皮擦。</summary>
    public const string Eraser = "M4.8 15.4 13.9 6.3a2 2 0 0 1 2.8 0l3 3a2 2 0 0 1 0 2.8l-6.5 6.5H7.4l-2.6-2.5a2 2 0 0 1 0-2.7ZM9 20.6h10";
    /// <summary>收藏（描边星，选中时由代码填色）。</summary>
    public const string StarLine = "M12 3.3 14.9 9l6.4.9-4.6 4.5 1.1 6.4-5.8-3.1-5.8 3.1 1.1-6.4L2.7 9.9 9.1 9 12 3.3Z";

    /// <summary>本身是实心几何、描边后会糊掉的图标（窗口按钮、加号、暂停等）。</summary>
    public static bool IsSolid(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return path == WinMin || path == WinMax || path == WinRestore || path == WinClose ||
               path == More || path == Plus || path == Add || path == Stop || path == Pause ||
               path == Check || path == Close || path == Trash;
    }


    // ------------------------------------------------------------ 生成式图标

    /// <summary>按极坐标生成 8 齿齿轮：内圈中心孔 + 梯形齿，偶奇填充自动挖空。</summary>
    private static string BuildGear()
    {
        const double cx = 12, cy = 12;
        const int teeth = 8;
        const double outer = 10.6, root = 7.9, hole = 3.4;
        var step = Math.PI * 2 / teeth;
        var halfTooth = step * 0.26;
        var halfGap = step * 0.20;
        var sb = new StringBuilder();

        for (var i = 0; i < teeth; i++)
        {
            var a = i * step - Math.PI / 2;
            AppendPoint(sb, i == 0, root, a - halfTooth - halfGap, cx, cy);
            AppendPoint(sb, false, outer, a - halfTooth, cx, cy);
            AppendPoint(sb, false, outer, a + halfTooth, cx, cy);
            AppendPoint(sb, false, root, a + halfTooth + halfGap, cx, cy);
        }
        sb.Append("Z ");
        // 中心孔：两段半圆拼成整圆，与齿形相反绕向交给偶奇规则处理
        sb.Append($"M{cx + hole:0.###} {cy:0.###}A{hole} {hole} 0 1 0 {cx - hole:0.###} {cy:0.###}A{hole} {hole} 0 1 0 {cx + hole:0.###} {cy:0.###}Z");
        return sb.ToString();
    }

    /// <summary>最大化 / 还原：两根 1.6 单位的方框描边，边线严格水平垂直。</summary>
    private static string BuildSquare(bool restore)
    {
        static string Ring(double x0, double y0, double x1, double y1, double w)
        {
            var outer = $"M{x0:0.###} {y0:0.###}h{x1 - x0:0.###}v{y1 - y0:0.###}h{-(x1 - x0):0.###}Z";
            // 内框反向绕（顺时针），非零规则下自动挖空
            var ix0 = x0 + w; var iy0 = y0 + w; var ix1 = x1 - w; var iy1 = y1 - w;
            var inner = $"M{ix0:0.###} {iy0:0.###}v{iy1 - iy0:0.###}h{ix1 - ix0:0.###}v{-(iy1 - iy0):0.###}Z";
            return outer + inner;
        }

        // 还原图标后景方框稍微偏右上，前景方框压住左下角，跟 Windows 的观感一致
        return restore
            ? Ring(8.6, 6.6, 17.4, 15.4, 1.6) + Ring(6.6, 8.6, 15.4, 17.4, 1.6)
            : Ring(6.6, 6.6, 17.4, 17.4, 1.6);
    }

    /// <summary>关闭：两条 45° 的实心斜杠拼成 X。两条必须同向绕，否则中心会被非零规则挖出洞。</summary>
    private static string BuildCross()
    {
        const double cx = 12, cy = 12, half = 5.2, thick = 0.8;
        var sb = new StringBuilder();
        AppendBar(sb, cx, cy, half, thick, 1);
        AppendBar(sb, cx, cy, half, thick, -1);
        return sb.ToString();
    }

    private static void AppendBar(StringBuilder sb, double cx, double cy, double half, double thick, int dir)
    {
        const double k = 0.70710678;
        double dx = k * dir, dy = k, nx = -dy, ny = dx;
        double ax = dx * half, ay = dy * half, bx = nx * thick, by = ny * thick;
        var pts = new (double X, double Y)[]
        {
            (cx - ax - bx, cy - ay - by),
            (cx + ax - bx, cy + ay - by),
            (cx + ax + bx, cy + ay + by),
            (cx - ax + bx, cy - ay + by),
        };

        // 屏幕坐标 y 向下：面积为正代表逆时针。统一成顺时针，重叠区才不会互相抵消。
        var area = 0.0;
        for (var i = 0; i < 4; i++)
        {
            var (x1, y1) = pts[i];
            var (x2, y2) = pts[(i + 1) % 4];
            area += x1 * y2 - x2 * y1;
        }
        var cw = area < 0;

        for (var i = 0; i < 4; i++)
        {
            var p = cw ? pts[i] : pts[3 - i];
            sb.Append(i == 0 ? "M" : "L");
            sb.Append(p.X.ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(' ');
            sb.Append(p.Y.ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(' ');
        }
        sb.Append("Z ");
    }

    private static void AppendPoint(StringBuilder sb, bool move, double radius, double angle, double cx, double cy)
    {
        var x = cx + radius * Math.Cos(angle);
        var y = cy + radius * Math.Sin(angle);
        sb.Append(move ? "M" : "L");
        sb.Append(x.ToString("0.###", CultureInfo.InvariantCulture));
        sb.Append(' ');
        sb.Append(y.ToString("0.###", CultureInfo.InvariantCulture));
        sb.Append(' ');
    }
}
