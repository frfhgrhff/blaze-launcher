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
        // （安装页、模组页都踩过）。这里用一层很淡的遮罩：壁纸仍然可见，
        // 但对比度稳定在可读范围。具体色值由主题提供（浅色主题用白色遮罩）。
        Background = Ui.Res("PageVeilBrush");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    /// <summary>页面构建后的异步加载（扫描文件、请求网络等）。</summary>
    public virtual Task LoadAsync() => Task.CompletedTask;

    public virtual void OnNavigatedAway() { }
}
