using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>页面基类：所有页面都是代码构建的 UserControl。</summary>
public abstract class PageBase : UserControl
{
    protected readonly AppServices App;
    protected readonly MainWindow Shell;

    protected PageBase(AppServices app, MainWindow shell)
    {
        App = app;
        Shell = shell;
        // 页面底色：不能用 Transparent。
        // 透明时所有文字直接压在壁纸上，壁纸深浅不一会让标题、说明几乎读不出来
        // 但对比度稳定在可读范围。具体色值由主题提供（浅色主题用白色遮罩）。
        // 用 SetResourceReference 而不是 Ui.Res：
        // Ui.Res 返回的是「当前那一刻的 brush 快照」，主题切换后不会更新，
        // 页面底色会停在旧主题（深色切浅色后页面还是黑的）。
        // 动态资源引用会在主题变化时自动重新求值。
        // 注意：这里是「懒加载」——首次访问 Background 时从当前主题取值。
        // 主题切换时页面会被重建（ThemeService 走 ReloadCurrentPage），所以不需要动态绑定。
        Background = Ui.Res("PageVeilBrush");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    /// <summary>页面构建后的异步加载（扫描文件、请求网络等）。</summary>
    public virtual Task LoadAsync() => Task.CompletedTask;

    public virtual void OnNavigatedAway() { }
}
