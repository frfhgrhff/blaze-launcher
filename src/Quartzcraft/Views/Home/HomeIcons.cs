namespace Quartzcraft.Views.Home;

/// <summary>
/// 首页专用图标（Geometry 路径字符串）。新图标只放这里，不往 Ico.cs 里塞，
/// 避免公共图标表被首页的局部需求越改越大。
/// </summary>
internal static class HomeIcons
{
    /// <summary>日历。</summary>
    public const string Calendar = "M7 2v2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V6a2 2 0 0 0-2-2h-2V2h-2v2H9V2H7Zm12 8H5v10h14V10Z";

    /// <summary>时钟。</summary>
    public const string Clock = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm0 2a8 8 0 1 1 0 16 8 8 0 0 1 0-16Zm-1 3v6l5 3 1-1.7-4-2.3V7h-2Z";

    /// <summary>启动。</summary>
    public const string Play = "M8 5.1v13.8a1 1 0 0 0 1.5.9l11-6.9a1 1 0 0 0 0-1.8l-11-6.9A1 1 0 0 0 8 5.1Z";

    /// <summary>上个月。</summary>
    public const string ChevronLeft = "M15.4 5.4 8.8 12l6.6 6.6 1.4-1.4L11.6 12l5.2-5.2-1.4-1.4Z";

    /// <summary>下个月。</summary>
    public const string ChevronRight = "M8.6 5.4 15.2 12l-6.6 6.6L7.2 17.2 12.4 12 7.2 6.8l1.4-1.4Z";

    /// <summary>火焰：连续游玩 / 热度。</summary>
    public const string Flame = "M13.4 2c.6 2.4-.4 3.7-1.6 5.1-1.3 1.5-2.9 3.2-2.9 6 0 2.2 1.2 3.9 2.8 4.7-.4-1.9.3-3.3 1.5-4.6.2 2.9 2.4 4 2.4 6.4 0 1.1-.5 2-1.3 2.6 2.9-.7 4.9-3.1 4.9-6.3 0-4.7-3.9-7.4-5.8-13.9ZM8.7 11.2c-3 1.9-4.9 5.2-4.9 8.7 0 1.4.3 2.7.9 3.8.1-2.9 1.7-4.6 3.2-6.1.9-1 1.5-2.2 1.4-3.9-.1-1.1-.4-1.9-.6-2.5Z";
}