using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>Breeze 助手的模型配置：免费在线接口 / 本地 Ollama / 自定义 OpenAI 兼容地址。</summary>
public sealed class AssistantSettingsDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly ComboBox _provider;
    private readonly TextBox _key;
    private readonly TextBox _model;
    private readonly TextBox _baseUrl;
    private readonly TextBlock _hint;
    private readonly TextBlock _testState = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };

    public AssistantSettingsDialog(AppServices app)
        : base("Breeze 助手设置", "接一个大模型用于闲聊和问答；安装、启动等动作仍由本地指令直接执行。", 540)
    {
        _app = app;
        var current = AssistantService.GetProvider(app.Settings.AssistantProvider);

        _provider = new ComboBox
        {
            ItemsSource = AssistantService.Providers.Select(p => p.Name).ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(AssistantService.Providers, p => p.Key == current.Key)),
            MinHeight = 34,
        };
        _key = Input(app.Settings.AssistantApiKey, "API Key（本地模型和 Pollinations 可留空）");
        _key.PasswordChar = '●';
        _model = Input(app.Settings.AssistantModel, "留空则使用该服务的默认模型");
        _baseUrl = Input(app.Settings.AssistantBaseUrl, "例如 https://api.example.com/v1");
        _hint = new TextBlock { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };

        Body.Children.Add(Field("服务提供方", _provider));
        Body.Children.Add(Field("API Key", _key));
        Body.Children.Add(Field("模型名", _model));
        Body.Children.Add(Field("自定义接口地址", _baseUrl));
        Body.Children.Add(_hint);

        var test = Ui.Button("测试连接", b => { _ = TestAsync(); }, icon: Ui.Icon(Ico.Link, 14));
        Body.Children.Add(new StackPanel { Spacing = 8, Children = { test, _testState } });

        _provider.SelectionChanged += (_, _) => UpdateFields();
        UpdateFields();

        AddCancel();
        AddFooter("保存", () =>
        {
            Save();
            Close(true);
            return Task.CompletedTask;
        }, primary: true);
    }

    private void UpdateFields()
    {
        var p = AssistantService.Providers[Math.Clamp(_provider.SelectedIndex, 0, AssistantService.Providers.Length - 1)];
        _hint.Text = p.Hint;
        _baseUrl.IsEnabled = p.Key == "custom";
        _key.IsEnabled = p.NeedsKey || p.Key is "openrouter" or "gemini" or "groq" or "custom";
        _model.Watermark = string.IsNullOrEmpty(p.DefaultModel) ? "模型名" : "默认：" + p.DefaultModel;
        if (string.IsNullOrWhiteSpace(_model.Text) && p.Key is "pollinations" or "gemini" or "groq" or "openrouter" or "ollama" or "lmstudio")
            _model.Text = "";
    }

    private Settings BuildPreview()
    {
        var p = AssistantService.Providers[Math.Clamp(_provider.SelectedIndex, 0, AssistantService.Providers.Length - 1)];
        return new Settings
        {
            AssistantProvider = p.Key,
            AssistantApiKey = string.IsNullOrWhiteSpace(_key.Text) ? null : _key.Text!.Trim(),
            AssistantModel = string.IsNullOrWhiteSpace(_model.Text) ? null : _model.Text!.Trim(),
            AssistantBaseUrl = string.IsNullOrWhiteSpace(_baseUrl.Text) ? null : _baseUrl.Text!.Trim(),
        };
    }

    private async Task TestAsync()
    {
        var preview = BuildPreview();
        if (preview.AssistantProvider == "local")
        {
            _testState.Text = "本地指令模式不需要联网，直接保存即可。";
            return;
        }
        if (!AssistantService.IsConfigured(preview))
        {
            _testState.Text = "请先填写 API Key（或自定义接口地址）。";
            return;
        }
        _testState.Text = "正在连接…";
        var result = await new AssistantService().TestAsync(preview);
        _testState.Text = result.Message;
        _testState.Foreground = Ui.Res(result.Ok ? "AccentBrush" : "TextMutedBrush");
    }

    private void Save()
    {
        var p = AssistantService.Providers[Math.Clamp(_provider.SelectedIndex, 0, AssistantService.Providers.Length - 1)];
        _app.Settings.AssistantProvider = p.Key;
        _app.Settings.AssistantApiKey = string.IsNullOrWhiteSpace(_key.Text) ? null : _key.Text!.Trim();
        _app.Settings.AssistantModel = string.IsNullOrWhiteSpace(_model.Text) ? null : _model.Text!.Trim();
        _app.Settings.AssistantBaseUrl = string.IsNullOrWhiteSpace(_baseUrl.Text) ? null : _baseUrl.Text!.Trim();
        _app.Settings.Save();
        Toast.Show(Owner as Window ?? this, "助手设置已保存", ToastKind.Success);
    }
}
