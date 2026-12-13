using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Services.Assistant;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// Breeze 助手整页（替代原来的弹窗）。
///
/// 三栏结构：
///   左：会话列表（新建 / 重命名 / 删除，按时间分组）
///   中：对话区（气泡 + 轻量 Markdown + 代码块复制 + 流式输出 + 停止）
///   下：输入区（Enter 发送 / Shift+Enter 换行 / 清空上下文）
///
/// 助手「动手」的能力来自 <see cref="AssistantActions"/>（本地关键词匹配，真去执行），
/// 闲聊和复杂问题才交给用户配置的在线模型。动作结果是一条带「已执行 / 未执行」标记的特殊消息。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "对话的 CTS 是纯托管对象，页面切走时已取消，随页面回收。")]
public sealed class AssistantPage : PageBase
{
    /// <summary>当前活着的助手页，供主窗口 / 错误提示直接调用（未接线时为 null）。</summary>
    public static AssistantPage? Current { get; private set; }

    private readonly AssistantStore _store;
    private readonly AssistantService _llm = new();
    private readonly AssistantActions _actions;

    private AssistantSession _session;

    private readonly StackPanel _sessionList = new() { Spacing = 2 };
    private readonly StackPanel _chat = new() { Spacing = 12 };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _input;
    private readonly Button _send;
    private readonly Button _clear;

    /// <summary>本轮附件：文本读入内容，图片转 data URL；发送后清空。</summary>
    private sealed record Attachment(string Path, string Name, bool IsImage, string? DataUrl, string? Text);

    private readonly List<Attachment> _attachments = new();
    private readonly StackPanel _attachRow = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        IsVisible = false,
    };
    private readonly TextBlock _providerLabel = new()
    {
        FontSize = 11.5,
        Foreground = Ui.Res("TextMutedBrush"),
        // 模型名可能很长；窄窗口下省略，不要顶到右侧按钮上
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.NoWrap,
    };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };

    private bool _busy;
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _dots;
    private TextBlock? _dotsLabel;
    private string _dotsBase = "";
    private int _dotPhase;

    /// <summary>流式回复时正在生长的那个气泡。</summary>
    private MarkdownPresenter? _streamBody;
    private readonly StringBuilder _streamBuffer = new();
    private bool _streamDirty;
    private AssistantMessage? _streamMessage;

    public AssistantPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _store = new AssistantStore();
        _session = _store.Find(_store.ActiveId) ?? _store.Sessions.FirstOrDefault() ?? _store.Create();
        _store.ActiveId = _session.Id;
        _actions = new AssistantActions(app, key => Shell?.Navigate(key), instance => Shell?.ToggleGameAsync(instance) ?? Task.CompletedTask);

        _input = new TextBox
        {
            Watermark = "说人话就行：装个 sodium / 检查 Java / 该分多少内存 / 也可以直接聊天",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            MinHeight = 62,
            MaxHeight = 150,
            VerticalContentAlignment = VerticalAlignment.Top,
        };

        _send = new Button
        {
            Classes = { "primary" },
            Content = new TextBlock { Text = "发送", FontSize = 12.5, FontWeight = FontWeight.SemiBold },
            Padding = new Thickness(18, 8),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        _send.Click += async (_, _) =>
        {
            if (_busy) StopGeneration();
            else await SendAsync();
        };

        _clear = new Button
        {
            Classes = { "ghost" },
            Content = new TextBlock { Text = "清空上下文", FontSize = 11.5 },
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        _clear.Click += async (_, _) => await ClearContextAsync();

        _scroll = new ScrollViewer
        {
            Content = _chat,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 2, 6, 2),
        };

        Content = BuildLayout();
        _input.KeyDown += OnInputKeyDown;
        _input.TextInput += OnInputTextInput;

        Current = this;
        RebuildSessionList();
        RenderSession();
        UpdateProviderLabel();
    }

    // ------------------------------------------------------------ 对外接口（主窗口接线用）

    /// <summary>把焦点放回输入框（从侧栏 / 快捷键切回助手页时调用）。</summary>
    public void FocusInput()
    {
        if (Dispatcher.UIThread.CheckAccess()) _input.Focus();
        else Dispatcher.UIThread.Post(() => _input.Focus());
    }

    /// <summary>
    /// 带着一句话直接提问（例如崩溃弹窗里的「问助手」按钮）。
    /// 会自动切到新会话并发送，避免把报错混进旧对话。
    /// </summary>
    public void Ask(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;

        void Run()
        {
            if (TopLevel.GetTopLevel(this) is null)
            {
                _input.Text = prompt;
                return;
            }
            if (_busy) StopGeneration();
            _session = _store.Create(title: null, save: true);
            RebuildSessionList();
            RenderSession();
            _input.Text = prompt;
            _ = SendAsync();
        }

        if (Dispatcher.UIThread.CheckAccess()) Run();
        else Dispatcher.UIThread.Post(Run);
    }

    // ------------------------------------------------------------ 布局

    private Control BuildLayout()
    {
        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("266,*"),
            Margin = new Thickness(22, 10, 22, 14),
            // 小窗口（980x640）下宁可裁掉边角，也不让内容顶出页面
            ClipToBounds = true,
        };

        root.Children.Add(BuildSessionPanel());

        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetColumn(right, 1);
        right.Children.Add(BuildHeader());

        var chatCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(16, 14, 10, 12),
            Margin = new Thickness(0, 12, 0, 0),
        };
        chatCard.Child = _scroll;
        Grid.SetRow(chatCard, 1);
        right.Children.Add(chatCard);

        var inputCard = new Border { Margin = new Thickness(0, 12, 0, 0) };
        inputCard.Child = BuildInputArea();
        Grid.SetRow(inputCard, 2);
        right.Children.Add(inputCard);

        root.Children.Add(right);
        return root;
    }

    private Control BuildSessionPanel()
    {
        var panel = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(12, 12, 8, 10),
            Margin = new Thickness(0, 0, 14, 0),
        };

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(2, 0, 4, 8) };
        head.Children.Add(new TextBlock { Text = "会话", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
        var add = new Button
        {
            Classes = { "icon" },
            Content = Ui.Icon(Ico.Plus, 14, "TextSecondaryBrush"),
            Width = 26,
            Height = 26,
        };
        ToolTip.SetTip(add, "新建会话");
        add.Click += (_, _) => NewSession();
        Grid.SetColumn(add, 1);
        head.Children.Add(add);
        grid.Children.Add(head);

        var scroll = new ScrollViewer
        {
            Content = _sessionList,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 0, 4, 0),
        };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);

        var foot = new TextBlock
        {
            Text = "对话保存在 assistant/sessions.json",
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
            Margin = new Thickness(2, 8, 4, 0),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 15.5,   // 中文长句需要更宽松的行高
        };
        Grid.SetRow(foot, 2);
        grid.Children.Add(foot);

        panel.Child = grid;
        return panel;
    }

    private Control BuildHeader()
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ClipToBounds = true,
        };

        var logo = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(13),
            Background = Ui.Res("AccentBrushSoft"),
            Child = Ui.Icon(IcoExtra.Assistant, 21, "AccentBrush"),
        };
        header.Children.Add(logo);

        var titles = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = "Breeze 助手", FontSize = 18, FontWeight = FontWeight.SemiBold });
        titles.Children.Add(_providerLabel);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        var provider = new Button
        {
            Classes = { "ghost" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    Ui.Icon(Ico.Sparkle, 13, "TextSecondaryBrush"),
                    new TextBlock { Text = "提供商 / 模型", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center },
                },
            },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        provider.Click += async (_, _) => await OpenSettingsAsync();
        Grid.SetColumn(provider, 2);
        header.Children.Add(provider);

        var settings = new Button
        {
            Classes = { "icon" },
            Content = Ui.Icon(Ico.Settings, 15, "TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(settings, "助手设置：提供商、API Key、资源简介翻译");
        settings.Click += async (_, _) => await OpenSettingsAsync();
        Grid.SetColumn(settings, 3);
        header.Children.Add(settings);

        return header;
    }

    private async Task AttachAsync()
    {
        var files = await FilePicker.PickFilesAsync(Shell, "选择附件", "文本 / 图片",
            "*.txt", "*.md", "*.json", "*.log", "*.yml", "*.yaml", "*.java", "*.py", "*.cs", "*.js", "*.ts",
            "*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif");
        if (files.Count == 0) return;

        foreach (var path in files)
        {
            if (_attachments.Count >= 8)
            {
                Toast.Show(Shell, "最多同时带 8 个附件", ToastKind.Warning);
                break;
            }
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                if (info.Length > 8L * 1024 * 1024)
                {
                    Toast.Show(Shell, $"{info.Name} 超过 8 MB，跳过", ToastKind.Warning);
                    continue;
                }

                var ext = info.Extension.ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif")
                {
                    var bytes = await File.ReadAllBytesAsync(path);
                    var mime = ext switch
                    {
                        ".png" => "image/png",
                        ".webp" => "image/webp",
                        ".gif" => "image/gif",
                        _ => "image/jpeg",
                    };
                    _attachments.Add(new Attachment(path, info.Name, true,
                        $"data:{mime};base64,{Convert.ToBase64String(bytes)}", null));
                }
                else
                {
                    string content;
                    using (var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                        content = await reader.ReadToEndAsync();
                    if (content.Length > 60000) content = content[..60000] + "\n…（内容过长，已截断）";
                    _attachments.Add(new Attachment(path, info.Name, false, null, content));
                }
            }
            catch (Exception ex)
            {
                Toast.Show(Shell, "读取附件失败：" + ex.Message, ToastKind.Error);
            }
        }

        RenderAttachments();
    }

    private void RenderAttachments()
    {
        _attachRow.Children.Clear();
        _attachRow.IsVisible = _attachments.Count > 0;
        foreach (var attachment in _attachments.ToList())
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            chip.Children.Add(new TextBlock
            {
                Text = attachment.Name,
                FontSize = 11,
                MaxWidth = 160,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var remove = new Button { Classes = { "icon" }, Width = 18, Height = 18, Content = Ui.Icon(Ico.Close, 11) };
            remove.Click += (_, _) => { _attachments.Remove(attachment); RenderAttachments(); };
            chip.Children.Add(remove);
            _attachRow.Children.Add(new Border
            {
                Classes = { "pill" },
                Background = Ui.Res("Panel2Brush"),
                Child = chip,
            });
        }
    }

    private void ClearAttachments()
    {
        _attachments.Clear();
        RenderAttachments();
    }

    private Control BuildInputArea()
    {
        var stack = new StackPanel { Spacing = 8 };

        // 附件：文本读进上下文，图片按多模态格式附在消息里（模型不支持时明确提示）。
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var attach = Ui.Button("附件", b => { _ = AttachAsync(); }, icon: Ui.Icon(Ico.Plus, 13));
        attach.Classes.Add("sm");
        tools.Children.Add(attach);
        tools.Children.Add(_attachRow);
        stack.Children.Add(tools);

        stack.Children.Add(_input);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        row.Children.Add(_status);
        Grid.SetColumn(_clear, 1);
        row.Children.Add(_clear);
        Grid.SetColumn(_send, 2);
        row.Children.Add(_send);

        _clear.Margin = new Thickness(0, 0, 8, 0);
        _send.Margin = new Thickness(0);
        stack.Children.Add(row);
        _status.Text = "Enter 发送 · Shift+Enter 换行";
        return stack;
    }

    // ------------------------------------------------------------ 会话

    private void NewSession()
    {
        _session = _store.Create();
        RebuildSessionList();
        RenderSession();
        _input.Focus();
    }

    private void SelectSession(AssistantSession session)
    {
        if (_busy) StopGeneration();
        _session = session;
        _store.ActiveId = session.Id;
        _store.Save();
        RebuildSessionList();
        RenderSession();
    }

    private async Task RenameSessionAsync(AssistantSession session)
    {
        if (Owner() is not { } owner) return;
        var name = await TextInputDialog.ShowAsync(owner, "重命名会话", "会话名称", session.Title);
        if (string.IsNullOrWhiteSpace(name)) return;
        _store.Rename(session.Id, name);
        RebuildSessionList();
    }

    private async Task DeleteSessionAsync(AssistantSession session)
    {
        if (Owner() is not { } owner) return;
        var ok = await ConfirmDialog.ShowAsync(owner, "删除会话",
            $"删除「{session.Title}」？这个会话里的聊天记录会一起删掉。", "删除", danger: true);
        if (!ok) return;
        if (session.Id == _session.Id && _busy) StopGeneration();
        _store.Delete(session.Id);
        _session = _store.Find(_store.ActiveId) ?? _store.Sessions.FirstOrDefault() ?? _store.Create(save: false);
        _store.Save();
        RebuildSessionList();
        RenderSession();
    }

    private void RebuildSessionList()
    {
        _sessionList.Children.Clear();
        var groups = GroupByTime(_store.Sessions);
        if (groups.Count == 0)
        {
            _sessionList.Children.Add(Ui.Wrap("还没有会话，点右上角「+」新建一个。", 11.5, "TextMutedBrush"));
            return;
        }

        foreach (var (label, sessions) in groups)
        {
            _sessionList.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Ui.Res("TextMutedBrush"),
                Margin = new Thickness(4, 8, 0, 4),
            });
            foreach (var session in sessions)
                _sessionList.Children.Add(BuildSessionRow(session));
        }
    }

    private static List<(string Label, List<AssistantSession> Sessions)> GroupByTime(IReadOnlyList<AssistantSession> sessions)
    {
        var today = DateTime.Today;
        var groups = new List<(string, List<AssistantSession>)>();
        void Add(string label, IEnumerable<AssistantSession> items)
        {
            var list = items.OrderByDescending(s => s.UpdatedAt).ToList();
            if (list.Count > 0) groups.Add((label, list));
        }

        Add("今天", sessions.Where(s => s.UpdatedAt.Date == today));
        Add("昨天", sessions.Where(s => s.UpdatedAt.Date == today.AddDays(-1)));
        Add("近 7 天", sessions.Where(s => s.UpdatedAt.Date < today.AddDays(-1) && s.UpdatedAt.Date >= today.AddDays(-6)));
        Add("更早", sessions.Where(s => s.UpdatedAt.Date < today.AddDays(-6)));
        return groups;
    }

    private Control BuildSessionRow(AssistantSession session)
    {
        var selected = session.Id == _session.Id;
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 4, 7),
            Margin = new Thickness(0, 1, 0, 1),
            Background = selected ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock
        {
            Text = Ui.Ellipsis(session.Title, 16),
            FontSize = 12.5,
            FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = Ui.Res(selected ? "TextPrimaryBrush" : "TextSecondaryBrush"),
        };
        ToolTip.SetTip(title, session.Title);
        texts.Children.Add(title);
        texts.Children.Add(new TextBlock
        {
            Text = $"{Fmt.TimeAgo(session.UpdatedAt)} · {session.Messages.Count} 条",
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        grid.Children.Add(texts);

        var rename = new Button
        {
            Classes = { "icon" },
            Content = Ui.Icon(Ico.Edit, 13, "TextMutedBrush"),
            Width = 24,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(rename, "重命名");
        rename.Click += async (_, _) => await RenameSessionAsync(session);
        Grid.SetColumn(rename, 1);
        grid.Children.Add(rename);

        var remove = new Button
        {
            Classes = { "icon" },
            Content = Ui.Icon(Ico.Trash, 13, "TextMutedBrush"),
            Width = 24,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(remove, "删除");
        remove.Click += async (_, _) => await DeleteSessionAsync(session);
        Grid.SetColumn(remove, 2);
        grid.Children.Add(remove);

        row.Child = grid;
        if (!selected)
        {
            row.PointerEntered += (_, _) => row.Background = Ui.Res("HoverBrush");
            row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        }
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            SelectSession(session);
        };
        return row;
    }

    private void RenderSession()
    {
        _chat.Children.Clear();
        if (_session.Messages.Count == 0)
        {
            _chat.Children.Add(BuildWelcome());
            return;
        }
        foreach (var message in _session.Messages) AppendBubble(message, scroll: false);
        ScrollToEnd();
    }

    private Control BuildWelcome()
    {
        var panel = new StackPanel
        {
            Spacing = 10,
            MaxWidth = 620,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(4, 8, 4, 8),
        };
        panel.Children.Add(new TextBlock { Text = "你好，我是 Breeze。", FontSize = 15, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(Ui.Wrap(
            "装版本、补前置、装模组、启动游戏、查 Java、推荐内存这些我能直接动手；" +
            "闲聊和复杂问题可以接一个在线模型（右上角「提供商 / 模型」）。", 12.5, "TextSecondaryBrush"));

        var chips = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var text in new[] { "检查 Java", "该分多少内存", "装个 sodium", "补前置模组", "启动游戏" })
        {
            var label = text;
            var chip = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 11.5 },
                Padding = new Thickness(11, 5),
                CornerRadius = new CornerRadius(999),
                Background = Ui.Res("Panel2Brush"),
                BorderBrush = Ui.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 6),
            };
            chip.Click += async (_, _) =>
            {
                if (_busy) return;
                _input.Text = label;
                await SendAsync();
            };
            chips.Children.Add(chip);
        }
        panel.Children.Add(chips);
        return panel;
    }

    // ------------------------------------------------------------ 消息气泡

    private void AppendBubble(AssistantMessage message, bool scroll = true)
    {
        if (message.Role == "user") _chat.Children.Add(BuildUserBubble(message));
        else if (message.Role == "action") _chat.Children.Add(BuildActionBubble(message));
        else _chat.Children.Add(BuildAssistantBubble(message.Text));
        if (scroll) ScrollToEnd();
    }

    private Control BuildUserBubble(AssistantMessage message)
    {
        return new Border
        {
            MaxWidth = 620,
            Padding = new Thickness(13, 9),
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("AccentBrushSoft"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock
            {
                Text = message.Text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19.4,   // 中文长句需要更宽松的行高
                Foreground = Ui.Res("TextPrimaryBrush"),
            },
        };
    }

    private Control BuildAssistantBubble(string text)
    {
        var body = new MarkdownPresenter();
        body.SetText(text);
        return WrapAssistant(body);
    }

    private Control WrapAssistant(Control body)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var avatar = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("Panel2Brush"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = Ui.Icon(IcoExtra.Assistant, 15, "AccentBrush"),
        };
        row.Children.Add(avatar);

        var bubble = new Border
        {
            MaxWidth = 660,
            Padding = new Thickness(13, 10),
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 0, 0, 0),
            Child = body,
        };
        Grid.SetColumn(bubble, 1);
        row.Children.Add(bubble);
        row.HorizontalAlignment = HorizontalAlignment.Left;
        return row;
    }

    private Control BuildActionBubble(AssistantMessage message)
    {
        var executed = message.Executed;
        var accent = executed ? "AccentBrush" : "WarningBrush";

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        head.Children.Add(Ui.Icon(executed ? Ico.Check : Ico.Warn, 13, accent));
        head.Children.Add(new TextBlock
        {
            Text = message.Badge ?? (executed ? "已执行" : "未执行"),
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Res(accent),
        });

        var body = new MarkdownPresenter { Margin = new Thickness(0, 5, 0, 0) };
        body.SetText(message.Text);

        var stack = new StackPanel { Spacing = 0, Children = { head, body } };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var avatar = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("AccentBrushSofter"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = Ui.Icon(IcoExtra.Assistant, 15, accent),
        };
        row.Children.Add(avatar);

        var bubble = new Border
        {
            MaxWidth = 660,
            Padding = new Thickness(13, 10),
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("AccentBrushSofter"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 0, 0, 0),
            Child = stack,
        };
        Grid.SetColumn(bubble, 1);
        row.Children.Add(bubble);
        row.HorizontalAlignment = HorizontalAlignment.Left;
        return row;
    }

    /// <summary>等 AI 时的「正在…」气泡，三个点会动。</summary>
    private Control AddProgressBubble(string text)
    {
        _dotsBase = text;
        _dotsLabel = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
        };
        var bubble = WrapAssistant(_dotsLabel);
        _chat.Children.Add(bubble);

        _dotPhase = 0;
        _dots?.Stop();
        _dots = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _dots.Tick += (_, _) =>
        {
            _dotPhase = (_dotPhase + 1) % 3;
            if (_dotsLabel is not null) _dotsLabel.Text = _dotsBase + new string('·', _dotPhase + 1);
        };
        _dots.Start();
        ScrollToEnd();
        return bubble;
    }

    private void SetProgress(string text)
    {
        _dotsBase = text;
        if (_dotsLabel is not null) _dotsLabel.Text = text;
        ScrollToEnd();
    }

    private void StopDots()
    {
        _dots?.Stop();
        _dots = null;
        _dotsLabel = null;
    }

    // ------------------------------------------------------------ 发送 / 流式

    private async Task SendAsync()
    {
        var raw = (_input.Text ?? "").Trim();
        if ((raw.Length == 0 && _attachments.Count == 0) || _busy) return;

        // 输入法还在组字时按回车 → 输入框里是半截拼音，别发出去
        if (LooksLikeRawPinyin(raw))
        {
            Log.Debug("Assistant", "检测到疑似未上屏拼音，暂不发送");
            return;
        }

        // 附件拼进本轮 user 消息：文本直接读进上下文，图片按多模态格式附带。
        var outbound = raw;
        var images = new List<string>();
        if (_attachments.Count > 0)
        {
            var sb = new StringBuilder(raw);
            var vision = AssistantService.GetProvider(App.Settings.AssistantProvider).Vision;
            foreach (var a in _attachments)
            {
                if (a.IsImage)
                {
                    if (vision && a.DataUrl is not null) images.Add(a.DataUrl);
                    else sb.Append("\n\n【图片 ").Append(a.Name)
                           .Append("】当前模型不支持图片输入（非多模态），只能看到文件名。");
                }
                else if (a.Text is not null)
                {
                    sb.Append("\n\n【附件 ").Append(a.Name).Append("】\n```\n")
                      .Append(a.Text).Append("\n```");
                }
            }
            outbound = sb.ToString().Trim();
        }

        var attachmentsNote = _attachments.Count == 0
            ? ""
            : (_attachments.Count > 0 && raw.Length == 0 ? "" : "\n") +
              "（附件：" + string.Join("、", _attachments.Select(a => a.Name)) + "）";
        var text = raw + attachmentsNote;
        ClearAttachments();

        _input.Text = "";
        SetBusy(true);

        var user = new AssistantMessage { Role = "user", Text = text };
        _store.Append(_session, user);
        if (_session.Messages.Count == 1) _chat.Children.Clear();
        AppendBubble(user);
        RebuildSessionList();

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var progress = AddProgressBubble("正在理解");
        string? reply = null;
        string? actionBadge = null;
        var wasAction = false;

        try
        {
            var result = await _actions.HandleAsync(text, SetProgress, ct);
            if (result.Handled)
            {
                wasAction = true;
                RemoveBubble(progress);
                StopDots();
                actionBadge = result.Badge;
                reply = result.Text;
            }
            else
            {
                RemoveBubble(progress);
                StopDots();

                if (!AssistantService.IsConfigured(App.Settings))
                {
                    reply = "这句我没太听懂。试试：「补前置模组」「装个 sodium」「装个 1.21.4 fabric」「检查 Java」「该分多少内存」。\n" +
                            "想闲聊或问复杂问题的话，点右上角「提供商 / 模型」接一个大模型；不想花钱可以先选 Pollinations（不用 Key），或者用本地 Ollama。";
                    AppendBubble(new AssistantMessage { Role = "assistant", Text = reply });
                }
                else
                {
                    _streamBuffer.Clear();
                    _streamBody = new MarkdownPresenter();
                    _streamMessage = new AssistantMessage { Role = "assistant", Text = "" };
                    var live = WrapAssistant(_streamBody);
                    _chat.Children.Add(live);
                    ScrollToEnd();

                    var full = await _llm.ChatStreamAsync(App.Settings, BuildTurns(outbound, images), AppendDelta, ct);
                    reply = full.Trim();
                    // 服务端不支持流式时会回退成一次性结果，这里补最后一次整段渲染
                    _streamBody.SetText(reply);
                    _streamMessage.Text = reply;
                    _store.Append(_session, _streamMessage);
                    _streamMessage = null;
                    _streamBody = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            RemoveBubble(progress);
            StopDots();
            var partial = _streamBuffer.ToString().Trim();
            if (_streamMessage is not null && partial.Length > 0)
            {
                _streamMessage.Text = partial + "\n\n（已停止）";
                _store.Append(_session, _streamMessage);
            }
            else
            {
                var note = new AssistantMessage { Role = "assistant", Text = "（已停止生成）" };
                _store.Append(_session, note);
                AppendBubble(note);
            }
            _streamMessage = null;
            _streamBody = null;
            reply = null;
        }
        catch (Exception ex)
        {
            RemoveBubble(progress);
            StopDots();
            _streamBody = null;
            _streamMessage = null;
            reply = "这条没做成：" + FsGuard.Explain(ex);
            var note = new AssistantMessage { Role = "assistant", Text = reply };
            _store.Append(_session, note);
            AppendBubble(note);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _streamBuffer.Clear();
            SetBusy(false);
            RebuildSessionList();
            _input.Focus();
        }

        if (wasAction && reply is not null)
        {
            var message = new AssistantMessage
            {
                Role = "action",
                Text = reply,
                Executed = actionBadge == "已执行",
                Badge = actionBadge,
                At = DateTime.Now,
            };
            _store.Append(_session, message);
            AppendBubble(message);
        }

        RebuildSessionList();
    }

    private void AppendDelta(string delta)
    {
        if (_streamBody is null) return;
        _streamBuffer.Append(delta);
        if (_streamDirty) return;
        _streamDirty = true;
        // 每帧最多重绘一次，避免逐字刷新把 UI 卡住（网络块可能一次几十个字）
        Dispatcher.UIThread.Post(() =>
        {
            _streamDirty = false;
            if (_streamBody is null) return;
            _streamBody.SetText(_streamBuffer.ToString());
            ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private List<AssistantService.ChatTurn> BuildTurns(string text, IReadOnlyList<string>? images = null)
    {
        var provider = AssistantService.GetProvider(App.Settings.AssistantProvider);
        var system =
            "你是 Breeze Launcher（开源的 Minecraft Java 版启动器）内置的助手，名字叫 Breeze。" +
            "请用简洁、友好的中文回答，可以用 Markdown（粗体、列表、代码块）。" +
            "你了解启动器的功能：实例库、资源下载、种子地图、区块编辑、投影预览、皮肤、假人 BOT、下载任务、联机、设置。" +
            "启动器的实际操作（安装、启动、检查 Java 等）由本地指令模式执行；用户想执行这些动作时，提示他直接说对应指令即可。" +
            "不要编造已经执行过的操作。\n" +
            $"当前环境：数据目录 {Paths.DataDir}；游戏目录 {App.CurrentGameDir}；实例数 {App.Instances.Instances.Count}。" +
            $"当前模型提供方：{provider.Name}。";

        var turns = new List<AssistantService.ChatTurn> { new("system", system) };
        foreach (var message in _session.Messages.TakeLast(14))
        {
            switch (message.Role)
            {
                case "user":
                    turns.Add(new AssistantService.ChatTurn("user", message.Text));
                    break;
                case "assistant":
                    turns.Add(new AssistantService.ChatTurn("assistant", message.Text));
                    break;
                case "action":
                    turns.Add(new AssistantService.ChatTurn("assistant", "（本地动作结果）" + message.Text));
                    break;
            }
        }
        if (!turns.Any(t => t.Role == "user" && t.Content == text))
            turns.Add(new AssistantService.ChatTurn("user", text));
        return turns;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        // 用 TextBlock 保持字号一致；颜色 / 字重交给按钮样式（primary / danger）
        _send.Content = new TextBlock
        {
            Text = busy ? "停止" : "发送",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
        };
        _send.Classes.Clear();
        _send.Classes.Add(busy ? "danger" : "primary");
        _status.Text = busy ? "正在生成…（点「停止」可以中断）" : "Enter 发送 · Shift+Enter 换行";
        _clear.IsEnabled = !busy;
    }

    private void StopGeneration() => _cts?.Cancel();

    private async Task ClearContextAsync()
    {
        if (_session.Messages.Count == 0) return;
        if (Owner() is not { } owner) return;
        var ok = await ConfirmDialog.ShowAsync(owner, "清空上下文",
            "清空当前会话的所有消息？会话本身和标题会保留。", "清空", danger: true);
        if (!ok) return;
        if (_busy) StopGeneration();
        _store.ClearMessages(_session);
        RefreshSessionView();
    }

    private void RefreshSessionView()
    {
        RebuildSessionList();
        RenderSession();
    }

    private void RemoveBubble(Control bubble) => _chat.Children.Remove(bubble);

    private void ScrollToEnd() =>
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);

    private Window? Owner()
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        return window ?? (Shell as Window) ?? global::Quartzcraft.App.MainWindow;
    }

    private async Task OpenSettingsAsync()
    {
        if (Owner() is not { } owner) return;
        await new AssistantSettingsDialog(App).ShowDialog(owner);
        UpdateProviderLabel();
    }

    private void UpdateProviderLabel()
    {
        var provider = AssistantService.GetProvider(App.Settings.AssistantProvider);
        var configured = AssistantService.IsConfigured(App.Settings);
        _providerLabel.Text = provider.Key == "local"
            ? "本地指令模式 · 不联网"
            : configured
                ? $"{provider.Name} · {AssistantService.ResolveModel(App.Settings)}"
                : $"{provider.Name} · 未配置 Key（点右侧设置）";
        _providerLabel.Foreground = Ui.Res(configured && provider.Key != "local" ? "TextSecondaryBrush" : "TextMutedBrush");
    }

    public override Task LoadAsync()
    {
        UpdateProviderLabel();
        return Task.CompletedTask;
    }

    public override void OnNavigatedAway()
    {
        if (_busy) StopGeneration();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_busy) StopGeneration();
        StopDots();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    // ------------------------------------------------------------ 输入法

    /// <summary>
    /// 判断输入法是否还在组字。反射拿不到就返回 false（退化成「回车即发送」），
    /// 下面 LooksLikeRawPinyin 再兜一层，避免把 "qidongyouxi" 这种半成品发出去。
    /// </summary>
    private bool IsImeComposing()
    {
        try
        {
            var top = TopLevel.GetTopLevel(_input);
            if (top is null) return false;
            var prop = top.GetType().GetProperty("TextInputMethodClient");
            if (prop?.GetValue(top) is { } client)
            {
                var comp = client.GetType().GetProperty("CompositionText");
                if (comp?.GetValue(client) is string text && !string.IsNullOrEmpty(text)) return true;
            }
        }
        catch { }
        return false;
    }

    private static bool LooksLikeRawPinyin(string text)
    {
        var t = text.Trim();
        if (t.Length < 4) return false;
        if (t.Any(c => c > 0x7F)) return false;
        // 带空格/标点基本是正常英文句子，别拦
        if (t.Contains(' ') || t.Contains(',') || t.Contains('.') || t.Contains('?') || t.Contains('!')) return false;
        if (!t.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;

        // 只盯「启动器动作的拼音串」这一小类，避免把 hello / jei 这种正常英文单词拦下来
        string[] launcherPinyin =
        {
            "qidong", "jiancha", "anzhuang", "zhuang", "neicun", "qianzhi",
            "mokuai", "youxi", "pifu", "qingli", "xiazai", "dakai", "bangwo",
        };
        return launcherPinyin.Any(p => t.Contains(p, StringComparison.Ordinal));
    }

    private async void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        // async void 没有 catch 的话，异常会直接冒到 SynchronizationContext 把进程带走。
        // 键盘处理器尤其危险：用户随手一按就可能触发。
        try
        {
            if (e.Key == Key.ImeProcessed) return;
            if (IsImeComposing()) return;
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                if (_busy) return;
                await SendAsync();
            }
        }
        catch (Exception ex)
        {
            Quartzcraft.Core.Log.Warn("Assistant", "发送失败：" + ex.Message);
            Toast.Show(Shell, "发送失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void OnInputTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is "\r" or "\n")
        {
            e.Handled = true;
            if (!_busy) _ = SendAsync();
        }
    }

    // ------------------------------------------------------------ 自检 / 截图用的演示数据

    /// <summary>
    /// 截图专用：塞一段演示对话（只在内存里，不落盘），
    /// 让出图能看到用户气泡、带 Markdown 的助手气泡、代码块和「已执行」动作消息。
    /// </summary>
    internal void SeedDemoForShots()
    {
        _chat.Children.Clear();
        var demo = new List<AssistantMessage>
        {
            new() { Role = "user", Text = "帮我看看这个报错，顺便推荐一下 1.21.4 能用的光影" },
            new()
            {
                Role = "assistant",
                Text = "这个报错是 **Java 版本不匹配**：1.21.4 需要 Java 21，你现在用的是 Java 17。\n\n" +
                       "解决步骤：\n" +
                       "1. 在「设置 → Java」里点「自动检测」\n" +
                       "2. 如果没找到，让我帮你装一个：直接说「检查 Java」\n" +
                       "3. 光影推荐 **Iris + Complementary**（对显卡友好），装好后在游戏里选 shaderpack\n\n" +
                       "启动参数大概是长这样：\n```\njava -Xmx4096M -XX:+UseG1GC -jar launcher.jar\n```",
            },
            new() { Role = "action", Text = "找到 2 个 Java：\n· Java 21 · Microsoft · C:\\Program Files\\Java\\jdk-21\\bin\\java.exe\n· Java 17 · Temurin · C:\\Program Files\\Java\\jdk-17\\bin\\java.exe", Executed = true, Badge = "已执行" },
            new() { Role = "user", Text = "那该分多少内存？" },
            new() { Role = "assistant", Text = "按你这个整合包（**38 个模组**）和 16 GB 物理内存，建议分配 **4096 MB**，给系统留足余量。要改的话去「设置 → 启动 → 内存」。" },
        };
        foreach (var message in demo) AppendBubble(message, scroll: false);
        ScrollToEnd();
    }

    // ------------------------------------------------------------ 开发入口（--assistant-shot <png>）

    /// <summary>从命令行解析 <c>--assistant-shot &lt;png&gt;</c>；没有就返回 null。</summary>
    public static (string Mode, string Path)? ParseDevArgs(string[] args)
    {
        static string? Value(string[] all, string key)
        {
            var index = Array.IndexOf(all, key);
            return index >= 0 && index + 1 < all.Length ? all[index + 1] : null;
        }

        if (Value(args, "--assistant-shot") is { Length: > 0 } shot) return ("shot", shot);
        return null;
    }

    /// <summary>
    /// 由 <see cref="AppServices"/> 构造时调用：命令行走的是 --assistant-shot 就把截图任务排进 UI 线程。
    /// 这样不用改 Program.cs（它已接好编辑器入口，助手入口沿用同一套“独立窗口 + 截图后退出”的做法）。
    /// </summary>
    internal static void ScheduleDevShotFromArgs()
    {
        if (Avalonia.Application.Current is not global::Quartzcraft.App) return;
        if (ParseDevArgs(Environment.GetCommandLineArgs()) is not { } request) return;
        Dispatcher.UIThread.Post(() => _ = RunDevAsync(request), DispatcherPriority.Background);
    }

    /// <summary>
    /// 独立窗口自测：new 出页面 → 完整布局 → 按 1240x780 / 980x640 各出一张 PNG，
    /// 用来确认两种尺寸都不溢出、聊天区可滚动、输入框固定底部。跑完直接退出程序。
    /// </summary>
    public static async Task RunDevAsync((string Mode, string Path) request)
    {
        Window? window = null;
        try
        {
            // 等主窗口建好（AppServices 构造早于 MainWindow）
            for (var i = 0; i < 50 && global::Quartzcraft.App.MainWindow is not MainWindow; i++)
                await Task.Delay(100);

            if (global::Quartzcraft.App.Current.Services is not { } services ||
                global::Quartzcraft.App.MainWindow is not MainWindow shell)
            {
                Log.Warn("Assistant", "截图入口没拿到 AppServices / MainWindow");
                return;
            }

            shell.Hide();

            var page = new AssistantPage(services, shell);
            page.SeedDemoForShots();

            window = new Window
            {
                Title = "Breeze 助手",
                Width = 1240,
                Height = 780,
                CanResize = false,
                SystemDecorations = SystemDecorations.None,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = Ui.Res("AppBrush"),
                Content = page,
            };
            window.Show();
            await Task.Delay(900);
            SaveWindow(window, request.Path);

            // 紧凑尺寸：确认 980x640 也不顶出去
            window.Width = 980;
            window.Height = 640;
            await Task.Delay(700);
            var full = Path.GetFullPath(request.Path);
            var dir = Path.GetDirectoryName(full) ?? Environment.CurrentDirectory;
            SaveWindow(window, Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + "-980x640.png"));
        }
        catch (Exception ex)
        {
            Log.Warn("Assistant", "助手截图失败：" + ex);
        }
        finally
        {
            try { window?.Close(); } catch { }
            await Task.Delay(250);
            try { global::Quartzcraft.App.Current.ShutdownApp(); } catch { }
        }
    }

    private static void SaveWindow(Window window, string pngPath)
    {
        var width = Math.Max(1, (int)Math.Round(window.Bounds.Width));
        var height = Math.Max(1, (int)Math.Round(window.Bounds.Height));
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(window);
        var full = Path.GetFullPath(pngPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        bitmap.Save(full);
        Log.Info("Assistant", $"截图已保存 {full}（{width}x{height}）");
    }
}

/// <summary>
/// 轻量 Markdown：只认 **粗体**、`行内代码`、``` 代码块（可复制）、- / 1. 列表、# 标题。
/// 不做完整 Markdown 解析——模型输出的九成内容就这几种，做个够用的就行。
/// </summary>
internal sealed class MarkdownPresenter : StackPanel
{
    public MarkdownPresenter()
    {
        Spacing = 6;
    }

    public void SetText(string? text)
    {
        Children.Clear();
        if (string.IsNullOrEmpty(text)) return;

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var joined = string.Join("\n", paragraph).Trim();
            paragraph.Clear();
            if (joined.Length == 0) return;
            Children.Add(BuildText(joined));
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // 代码块
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var lang = trimmed[3..].Trim();
                var code = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    code.AppendLine(lines[i]);
                    i++;
                }
                Children.Add(BuildCode(code.ToString().TrimEnd(), lang));
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            // 标题
            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                var level = trimmed.TakeWhile(c => c == '#').Count();
                var heading = trimmed[level..].Trim();
                if (heading.Length > 0)
                {
                    FlushParagraph();
                    Children.Add(new TextBlock
                    {
                        Text = heading,
                        FontSize = level <= 1 ? 15.5 : level == 2 ? 14 : 13,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 19.4,   // 中文长句需要更宽松的行高
                    });
                    continue;
                }
            }

            // 列表项
            if (IsBullet(trimmed, out var bulletText) || IsOrdered(trimmed, out _, out bulletText))
            {
                FlushParagraph();
                var isOrdered = IsOrdered(trimmed, out var order, out _);
                var mark = isOrdered ? order + "." : "·";
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                row.Children.Add(new TextBlock
                {
                    Text = mark,
                    FontSize = 12.5,
                    Foreground = Ui.Res("TextSecondaryBrush"),
                    Margin = new Thickness(2, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                });
                var item = BuildText(bulletText);
                Grid.SetColumn(item, 1);
                row.Children.Add(item);
                Children.Add(row);
                continue;
            }

            paragraph.Add(line);
        }
        FlushParagraph();
    }

    private static bool IsBullet(string line, out string text)
    {
        text = "";
        if (line.Length < 2) return false;
        var c = line[0];
        if ((c == '-' || c == '*' || c == '+') && (line[1] == ' ' || line[1] == '\t'))
        {
            text = line[1..].Trim();
            return true;
        }
        return false;
    }

    private static bool IsOrdered(string line, out string number, out string text)
    {
        number = "";
        text = "";
        var i = 0;
        while (i < line.Length && char.IsDigit(line[i])) i++;
        if (i == 0 || i >= line.Length) return false;
        if (line[i] != '.' && line[i] != ')') return false;
        if (i + 1 >= line.Length || (line[i + 1] != ' ' && line[i + 1] != '\t')) return false;
        number = line[..i];
        text = line[(i + 1)..].Trim();
        return true;
    }

    private static Control BuildText(string text)
    {
        var block = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextPrimaryBrush"),
        };

        var index = 0;
        while (index < text.Length)
        {
            var bold = text.IndexOf("**", index, StringComparison.Ordinal);
            var code = text.IndexOf('`', index);
            var next = -1;
            var isBold = false;
            if (bold >= 0 && (code < 0 || bold < code)) { next = bold; isBold = true; }
            else if (code >= 0) next = code;

            if (next < 0)
            {
                block.Inlines!.Add(new Run(text[index..]));
                break;
            }

            if (next > index) block.Inlines!.Add(new Run(text[index..next]));

            if (isBold)
            {
                var end = text.IndexOf("**", next + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    block.Inlines!.Add(new Run(text[next..]));
                    break;
                }
                block.Inlines!.Add(new Run(text[(next + 2)..end]) { FontWeight = FontWeight.SemiBold });
                index = end + 2;
            }
            else
            {
                var end = text.IndexOf('`', next + 1);
                if (end < 0)
                {
                    block.Inlines!.Add(new Run(text[next..]));
                    break;
                }
                block.Inlines!.Add(new Run(text[(next + 1)..end])
                {
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    Foreground = Ui.Res("AccentBrush"),
                });
                index = end + 1;
            }
        }
        return block;
    }

    private Control BuildCode(string code, string lang)
    {
        var copy = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(7, 2),
            Content = new TextBlock { Text = "复制", FontSize = 10.5 },
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(code);
                Toast.Show(this, "代码已复制", ToastKind.Success);
            }
        };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(lang) ? "代码" : lang,
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(copy, 1);
        head.Children.Add(copy);

        var body = new TextBlock
        {
            Text = code,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextPrimaryBrush"),
            Margin = new Thickness(0, 2, 0, 0),
        };

        return new Border
        {
            Background = Ui.Res("ElevatedBrush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 8, 9),
            Child = new StackPanel { Spacing = 0, Children = { head, body } },
        };
    }
}
