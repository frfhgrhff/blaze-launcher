using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Controls;

/// <summary>
/// 可复用的「原文 / 中文译文」文字控件，给下载页的资源简介用。
///
/// 用法：<code>new TranslatedText(app, "modrinth:AANobbMI", "Sodium", e.Description)</code>
///  - 一挂到界面上就开始异步翻译，翻译好之后原地替换文字；
///  - 没配 AI、翻译失败、开关关掉 → 保持原文，旁边标「原文」，鼠标悬停能看到原因；
///  - 右键菜单可以「重新翻译」（跳过缓存）。
///
/// 刻意不做的事：不伪造译文。没有 Key 就老老实实显示英文 + 「未配置 AI，无法翻译」。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "翻译控件的 CTS 是纯托管对象，控件随视觉树回收；取消逻辑已在 DetachedFromVisualTree 里处理。")]
public sealed class TranslatedText : UserControl
{
    private readonly ResourceTranslate _translator;
    private readonly string _resourceId;
    private readonly string _title;
    private readonly string _source;
    private readonly TextBlock _text;
    private readonly TextBlock _badge;
    private readonly Button _retry;

    private bool _started;
    private CancellationTokenSource? _cts;

    public TranslatedText(
        AppServices app,
        string resourceId,
        string title,
        string text,
        double fontSize = 12.5,
        ResourceTranslate? translator = null)
    {
        _translator = translator ?? ResourceTranslate.For(app);
        _resourceId = resourceId;
        _title = title;
        _source = text ?? "";

        _text = new TextBlock
        {
            Text = _source,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextSecondaryBrush"),
        };

        _badge = new TextBlock
        {
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };

        _retry = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(6, 1),
            Content = new TextBlock { Text = "重新翻译", FontSize = 10.5 },
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _retry.Click += async (_, _) => await TranslateAsync(force: true);

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _badge, _retry },
        };

        Content = new StackPanel { Spacing = 2, Children = { _text, bar } };

        var menu = new ContextMenu();
        var retranslate = new MenuItem { Header = "重新翻译" };
        retranslate.Click += async (_, _) => await TranslateAsync(force: true);
        var copy = new MenuItem { Header = "复制原文" };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(_source);
        };
        menu.Items.Add(retranslate);
        menu.Items.Add(copy);
        ContextMenu = menu;

        // 只在真正可见时翻译，离开可视树就取消：
        // 列表滚动会不断创建 / 回收这些控件，不取消的话
        // 滚走的那一批仍在占并发名额，新滚进来的就要排队，
        // 表现同样是「一直卡在翻译中」。
        AttachedToVisualTree += (_, _) => _ = TranslateAsync();
        DetachedFromVisualTree += (_, _) =>
        {
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = null;
            }
            catch { }
        };

        if (!_translator.CanTranslate)
        {
            ShowNote("未配置 AI，无法翻译");
        }
        else if (!_translator.Enabled)
        {
            ShowNote("资源简介翻译已关闭（可在助手设置里打开）");
        }
    }

    /// <summary>当前显示的文字（译文或原文）。</summary>
    public string CurrentText => _text.Text ?? "";

    /// <summary>是否已经显示译文。</summary>
    public bool IsTranslated { get; private set; }

    /// <summary>手动触发翻译。<paramref name="force"/> 为 true 时跳过缓存。</summary>
    public async Task TranslateAsync(bool force = false)
    {
        if (_started && !force) return;
        _started = true;
        if (string.IsNullOrWhiteSpace(_source)) return;

        if (!_translator.CanTranslate)
        {
            ShowNote("未配置 AI，无法翻译");
            return;
        }
        if (!_translator.Enabled)
        {
            ShowNote("资源简介翻译已关闭");
            return;
        }

        // 换新 CTS 前先释放旧的：反复重试会不断累积未释放的 CTS，
        // 每个都挂着 linked token 注册，久了会拖慢线程池。
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SetNote("翻译中…", showRetry: false);
        try
        {
            var result = await _translator.TranslateAsync(_resourceId, _title, _source, ct, force);
            if (ct.IsCancellationRequested) return;

            if (result.Translated)
            {
                IsTranslated = true;
                _text.Text = result.Text;
                _text.Foreground = Ui.Res("TextPrimaryBrush");
                ToolTip.SetTip(_text, "原文：" + _source);
                SetNote("译", showRetry: true);
            }
            else
            {
                IsTranslated = false;
                _text.Text = _source;
                _text.Foreground = Ui.Res("TextSecondaryBrush");
                SetNote(result.Note ?? "原文", showRetry: true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _text.Text = _source;
            ShowNote("翻译失败：" + ex.Message);
        }
    }

    private void SetNote(string text, bool showRetry)
    {
        _badge.Text = text;
        _badge.IsVisible = text.Length > 0;
        _badge.Foreground = Ui.Res(IsTranslated ? "AccentBrush" : "TextMutedBrush");
        _retry.IsVisible = showRetry && _translator.CanTranslate && _translator.Enabled;
        ToolTip.SetTip(_badge, text);
    }

    private void ShowNote(string text)
    {
        _badge.Text = text;
        _badge.IsVisible = true;
        _badge.Foreground = Ui.Res("TextMutedBrush");
        ToolTip.SetTip(_badge, text);
    }
}
