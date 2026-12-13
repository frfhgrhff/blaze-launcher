using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Quartzcraft.Views.Dialogs;

/// <summary>二次确认。危险操作（删除 / 覆盖）使用红色主按钮。</summary>
public sealed class ConfirmDialog : DialogBase
{
    private bool _result;

    private ConfirmDialog(string title, string message, string confirmText, bool danger) : base(title, null, 430)
    {
        var text = new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20.2,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextPrimaryBrush"),
        };
        Body.Children.Add(text);

        AddCancel("取消");
        var confirm = AddFooter(confirmText, () =>
        {
            _result = true;
            Close();
            return Task.CompletedTask;
        }, primary: !danger);

        if (danger)
        {
            confirm.Background = Ui.Res("DangerBrush");
            confirm.BorderThickness = new Thickness(0);
            confirm.CornerRadius = new CornerRadius(9);
        }
    }

    /// <summary>供自动化截图 / 测试使用，返回未弹出的实例。</summary>
    internal static ConfirmDialog Create(string title, string message, string confirmText, bool danger) =>
        new(title, message, confirmText, danger);

    public static async Task<bool> ShowAsync(Window owner, string title, string message, string confirmText = "确定", bool danger = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmText, danger);
        await dialog.ShowDialog(owner);
        return dialog._result;
    }
}
