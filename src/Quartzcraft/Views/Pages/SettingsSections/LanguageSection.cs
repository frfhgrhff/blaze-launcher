using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages.SettingsSections;

/// <summary>
/// 设置页「语言」卡片：下拉选择界面语言，切换后立即生效并保存到 settings.json。
/// 只返回一个 Control，由设置页决定放在哪个分组；主窗口接线后即可使用。
/// </summary>
public static class LanguageSection
{
    /// <summary>构建语言选择卡片。onChanged 在语言真正改变后调用（用于重建当前页面）。</summary>
    public static Control Build(AppServices app, Action onChanged)
    {
        var stack = new StackPanel { Spacing = 12 };

        var head = new StackPanel { Spacing = 2 };
        head.Children.Add(new TextBlock
        {
            Text = L.T("language.title"),
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
        });
        head.Children.Add(new TextBlock
        {
            Text = L.T("language.subtitle"),
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 23.2,   // 中文长句需要更宽松的行高
        });
        stack.Children.Add(head);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = L.T("language.hint"),
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
        });
        text.Children.Add(new TextBlock
        {
            Text = L.T("language.sync_hint"),
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            MaxWidth = 420,
        });

        // 这一行把「界面语言 → 游戏内 lang」直接摊开，用户切完就能看到会写什么。
        var gameLanguage = new TextBlock
        {
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
        };
        text.Children.Add(gameLanguage);
        row.Children.Add(text);

        var combo = new ComboBox
        {
            ItemsSource = L.Languages,
            Width = 220,
            MinHeight = 34,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var selectedIndex = 0;
        for (var i = 0; i < L.Languages.Count; i++)
        {
            if (!string.Equals(L.Languages[i].Code, L.Current, StringComparison.OrdinalIgnoreCase)) continue;
            selectedIndex = i;
            break;
        }
        combo.SelectedIndex = selectedIndex;

        void RefreshGameLanguage()
        {
            gameLanguage.Text = $"{L.T("language.current")}: {L.Current} → lang:{GameLanguage.Map(L.Current)}";
        }
        RefreshGameLanguage();

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not LauncherLanguage selected) return;
            if (string.Equals(selected.Code, L.Current, StringComparison.OrdinalIgnoreCase)) return;

            // 先落盘再切语言：LanguageChanged 的订阅方重建界面时，读到的设置已经是新语言。
            app.Settings.Language = selected.Code;
            try { app.Settings.Save(); }
            catch (Exception ex) { Log.Warn("I18n", "保存语言设置失败：" + ex.Message); }

            L.SetLanguage(selected.Code);   // 立即刷新 L.Current
            RefreshGameLanguage();
            onChanged?.Invoke();
        };

        Grid.SetColumn(combo, 1);
        row.Children.Add(combo);
        stack.Children.Add(row);

        return Ui.Card(stack, "18");
    }
}
