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
        Background = Brushes.Transparent;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    /// <summary>页面构建后的异步加载（扫描文件、请求网络等）。</summary>
    public virtual Task LoadAsync() => Task.CompletedTask;

    public virtual void OnNavigatedAway() { }
}
