using System.Threading.Tasks;
using Avalonia.Controls;

namespace Quartzcraft.Views.Dialogs;

/// <summary>单行文本输入（重命名、新建文件夹等）。</summary>
public sealed class TextInputDialog : DialogBase
{
    private readonly TextBox _input;
    private string? _result;

    private TextInputDialog(string title, string label, string initial) : base(title, null, 430)
    {
        _input = Input(initial);
        Body.Children.Add(Field(label, _input));
        _input.AttachedToVisualTree += (_, _) =>
        {
            _input.Focus();
            _input.SelectAll();
        };
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                Submit();
                e.Handled = true;
            }
        };

        AddCancel();
        AddFooter("确定", () =>
        {
            Submit();
            return Task.CompletedTask;
        }, primary: true);
    }

    private void Submit()
    {
        _result = _input.Text?.Trim();
        Close();
    }

    internal static TextInputDialog Create(string title, string label, string initial) =>
        new(title, label, initial);

    public static async Task<string?> ShowAsync(Window owner, string title, string label, string initial = "")
    {
        var dialog = new TextInputDialog(title, label, initial);
        await dialog.ShowDialog(owner);
        return string.IsNullOrWhiteSpace(dialog._result) ? null : dialog._result;
    }
}
