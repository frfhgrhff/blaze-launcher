using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Services.Skin;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 简易皮肤像素编辑器：64×64 / 64×32 的 PNG 直接按像素涂改，保存成新皮肤。
/// 只做「能改颜色、能吸色、能撤销」这三件最常用的事，不试图代替专业像素画工具。
/// </summary>
public sealed class SkinEditorDialog : DialogBase
{
    private static readonly string[] Palette =
    {
        "#000000", "#3F3F3F", "#7F7F7F", "#BFBFBF", "#FFFFFF",
        "#7A4B2A", "#B57A4B", "#E0B08A", "#F2D3B3", "#5C3A1E",
        "#7A1F1F", "#C0392B", "#E74C3C", "#F39C12", "#F1C40F",
        "#1E5B2A", "#27AE60", "#2ECC71", "#1F6F8B", "#3498DB",
        "#2C3E70", "#5B4B9A", "#9B59B6", "#E84393",
    };

    private readonly AppServices _app;
    private readonly byte[] _rgba;
    private readonly int _w, _h;
    private readonly Image _view = new()
    {
        Stretch = Stretch.Fill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Stack<byte[]> _undo = new();
    private readonly Border _colorPreview = new() { Width = 26, Height = 26, CornerRadius = new CornerRadius(8) };
    private (byte R, byte G, byte B, byte A) _color = (60, 201, 140, 255);
    private bool _painting;
    private bool _saved;

    public SkinEditorDialog(AppServices app, SkinEntry source) : base("皮肤编辑器", "左键涂色，右键吸取颜色；保存后会生成一张新的皮肤。", 720)
    {
        _app = app;
        var image = app.Skins.Load(source);
        if (image is null) throw new InvalidOperationException("这张皮肤读不出来，无法编辑。");
        _w = image.Width;
        _h = image.Height;
        _rgba = (byte[])image.Rgba.Clone();

        var scale = _w <= 64 ? 8 : 4;
        _view.Width = _w * scale;
        _view.Height = _h * scale;
        RenderOptions.SetBitmapInterpolationMode(_view, BitmapInterpolationMode.None);
        _view.PointerPressed += OnPressed;
        _view.PointerMoved += OnMoved;
        _view.PointerReleased += (_, _) => { _painting = false; };
        _view.PointerCaptureLost += (_, _) => { _painting = false; };
        Refresh();

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(new TextBlock
        {
            Text = $"{source.Name} · {_w}×{_h}",
            FontSize = 12,
            Foreground = Ui.Res("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        toolbar.Children.Add(Ui.Button("撤销", _ => Undo(), icon: Ui.Icon(Ico.Refresh, 13)));
        toolbar.Children.Add(Ui.Button("橡皮擦", _ => SetColor(0, 0, 0, 0), icon: Ui.Icon(Ico.Close, 13)));
        toolbar.Children.Add(new TextBlock { Text = "当前颜色", FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        toolbar.Children.Add(_colorPreview);
        Body.Children.Add(toolbar);

        var stage = new Border
        {
            Classes = { "card2" },
            Background = Ui.Res("PanelBrush"),
            Padding = new Thickness(10),
            Child = _view,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Body.Children.Add(stage);

        var swatches = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var hex in Palette)
        {
            var brush = Brush.Parse(hex);
            var swatch = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(7),
                Background = brush,
                BorderBrush = Ui.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
            };
            swatch.Click += (_, _) =>
            {
                if (brush is ISolidColorBrush solid) SetColor(solid.Color.R, solid.Color.G, solid.Color.B, 255);
            };
            swatches.Children.Add(swatch);
        }
        Body.Children.Add(swatches);

        var hexBox = Input("#3CC98C", "也可以输入 #RRGGBB");
        hexBox.Width = 140;
        hexBox.TextChanged += (_, _) =>
        {
            var text = hexBox.Text?.Trim();
            if (text is null || !text.StartsWith('#')) return;
            try
            {
                if (Color.TryParse(text, out var color)) SetColor(color.R, color.G, color.B, 255);
            }
            catch { }
        };
        Body.Children.Add(Field("自定义颜色", hexBox, "输入十六进制颜色后按回车，再用左键涂抹。"));

        AddCancel();
        AddFooter("保存为新皮肤", SaveAsync, primary: true);
    }

    private void SetColor(byte r, byte g, byte b, byte a)
    {
        _color = (r, g, b, a);
        _colorPreview.Background = a == 0
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb(255, r, g, b));
        _colorPreview.BorderBrush = Ui.Res("BorderBrushSoft");
        _colorPreview.BorderThickness = new Thickness(1);
    }

    private void Paint(Point p, bool pick)
    {
        var sx = (int)(p.X / Math.Max(1, _view.Bounds.Width) * _w);
        var sy = (int)(p.Y / Math.Max(1, _view.Bounds.Height) * _h);
        if (sx < 0 || sy < 0 || sx >= _w || sy >= _h) return;

        var i = (sy * _w + sx) * 4;
        if (pick)
        {
            SetColor(_rgba[i], _rgba[i + 1], _rgba[i + 2], _rgba[i + 3]);
            return;
        }
        if (_rgba[i] == _color.R && _rgba[i + 1] == _color.G && _rgba[i + 2] == _color.B && _rgba[i + 3] == _color.A)
            return;
        _rgba[i] = _color.R;
        _rgba[i + 1] = _color.G;
        _rgba[i + 2] = _color.B;
        _rgba[i + 3] = _color.A;
        Refresh();
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_view);
        var pick = point.Properties.IsRightButtonPressed;
        if (!pick && !point.Properties.IsLeftButtonPressed) return;
        _undo.Push((byte[])_rgba.Clone());
        if (_undo.Count > 30) _undo.TrimBottom();
        _painting = !pick;
        e.Pointer.Capture(_view);
        Paint(e.GetPosition(_view), pick);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_painting) return;
        if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed) { _painting = false; return; }
        Paint(e.GetPosition(_view), pick: false);
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        var previous = _undo.Pop();
        Array.Copy(previous, _rgba, _rgba.Length);
        Refresh();
    }

    private void Refresh()
    {
        try
        {
            var wb = new WriteableBitmap(new PixelSize(_w, _h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using (var fb = wb.Lock())
            {
                for (var y = 0; y < _h; y++)
                {
                    for (var x = 0; x < _w; x++)
                    {
                        var i = (y * _w + x) * 4;
                        var a = _rgba[i + 3];
                        // Bgra8888 + Unpremul：直接按 BGRA 顺序写，保持透明像素完全透明
                        var px = (uint)((a << 24) | (_rgba[i + 2] << 16) | (_rgba[i + 1] << 8) | _rgba[i]);
                        Marshal.WriteInt32(fb.Address + y * fb.RowBytes + x * 4, unchecked((int)px));
                    }
                }
            }
            _view.Source = wb;
        }
        catch (Exception ex)
        {
            Log.Warn("SkinEditor", "刷新像素失败：" + ex.Message);
        }
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "位图所有权移交给 Image/Border 控件，由控件负责释放，外部再 Dispose 会打断绘制。")]
    private async Task SaveAsync()
    {
        if (_saved)
        {
            Close();
            return;
        }
        try
        {
            Paths.EnsureDir(Paths.SkinsDir);
            var name = $"edited-{DateTime.Now:MMdd-HHmmss}";
            var path = Path.Combine(Paths.SkinsDir, name + ".png");
            var wb = new WriteableBitmap(new PixelSize(_w, _h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using (var fb = wb.Lock())
            {
                for (var y = 0; y < _h; y++)
                {
                    for (var x = 0; x < _w; x++)
                    {
                        var i = (y * _w + x) * 4;
                        var a = _rgba[i + 3];
                        var px = (uint)((a << 24) | (_rgba[i + 2] << 16) | (_rgba[i + 1] << 8) | _rgba[i]);
                        Marshal.WriteInt32(fb.Address + y * fb.RowBytes + x * 4, unchecked((int)px));
                    }
                }
            }
            await using (var stream = File.Create(path))
                wb.Save(stream);

            var entry = _app.Skins.Import(path);
            if (entry is null)
            {
                Toast.Show(this, "保存完成，但皮肤格式校验没通过，请检查尺寸是否为 64×64 或 64×32。", ToastKind.Warning, 7000);
                return;
            }
            _saved = true;
            Toast.Show(this, $"已保存新皮肤：{entry.Name}", ToastKind.Success);
            Close();
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message);
            Toast.Show(this, "保存失败：" + ex.Message, ToastKind.Error, 7000);
        }
    }

    public static async Task<bool> ShowAsync(Window owner, AppServices app, SkinEntry source)
    {
        try
        {
            var dialog = new SkinEditorDialog(app, source);
            await dialog.ShowDialog(owner);
            return dialog._saved;
        }
        catch (Exception ex)
        {
            Toast.Show(owner, ex.Message, ToastKind.Error, 6000);
            return false;
        }
    }
}

internal static class StackExtensions
{
    /// <summary>只保留最近的撤销快照，避免一直涂一直吃内存。</summary>
    public static void TrimBottom<T>(this Stack<T> stack)
    {
        if (stack.Count <= 30) return;
        var keep = stack.ToArray();
        stack.Clear();
        var take = Math.Min(30, keep.Length);
        for (var i = take - 1; i >= 0; i--) stack.Push(keep[i]);
    }
}
