using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>添加账号：离线 / 微软正版 / 第三方皮肤站。</summary>
public sealed class AddAccountDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly StackPanel _host = new() { Spacing = 12 };

    private int _tab;

    public Account? Created { get; private set; }

    public AddAccountDialog(AppServices app)
        : base("添加账号", "离线账号立刻可用；正版走微软设备码；皮肤站走 Yggdrasil 认证。", 480)
    {
        _app = app;

        var tabs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), Margin = new Thickness(0, 0, 0, 2) };
        var labels = new[] { "离线", "正版", "皮肤站" };
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            var btn = new Button
            {
                Content = labels[i],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 7),
                FontSize = 12.5,
                Margin = new Thickness(i == 0 ? 0 : 3, 0, i == 2 ? 0 : 3, 0),
            };
            btn.Click += (_, _) => { _tab = index; Render(); };
            Grid.SetColumn(btn, i);
            tabs.Children.Add(btn);
        }

        Body.Children.Add(tabs);
        Body.Children.Add(_host);

        AddCancel("取消");
        Render();
    }

    private void Render()
    {
        // tab 高亮
        if (Body.Children[0] is Grid g)
        {
            for (var i = 0; i < g.Children.Count; i++)
            {
                if (g.Children[i] is not Button b) continue;
                var on = i == _tab;
                b.Background = on ? Ui.Res("AccentBrushSoft") : Ui.Res("Panel2Brush");
                b.Foreground = on ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush");
                b.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }

        _host.Children.Clear();
        _host.Children.Add(_tab switch
        {
            1 => BuildMicrosoft(),
            2 => BuildThirdParty(),
            _ => BuildOffline(),
        });
    }

    // ---------------------------------------------------------- 离线

    private Control BuildOffline()
    {
        var name = new TextBox { Watermark = "游戏内名字，例如 qingshan33", Text = _app.Settings.PlayerName };
        var status = Hint("离线模式不需要密码，进入任何服务器都不会验证身份。");

        var add = new Button
        {
            Classes = { "primary" },
            Content = "添加离线账号",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(10, 9),
        };
        add.Click += (_, _) =>
        {
            var n = (name.Text ?? "").Trim();
            if (n.Length < 2 || n.Length > 16)
            {
                status.Text = "名字需要 2~16 个字符。";
                return;
            }
            try
            {
                Created = _app.Accounts.AddOffline(n);
                _app.Settings.PlayerName = n;
                _app.Settings.Save();
                Close();
            }
            catch (Exception ex) { status.Text = "添加失败：" + ex.Message; }
        };

        return Panel(name, status, add);
    }

    // ---------------------------------------------------------- 微软

    private Control BuildMicrosoft()
    {
        var clientId = new TextBox
        {
            Watermark = "Azure 应用的 Client ID（留空则用内置值）",
            Text = Environment.GetEnvironmentVariable("QC_MS_CLIENT_ID") ?? "",
        };
        var status = Hint("点下面的按钮会给你一个短代码，到 microsoft.com/link 输入即可，不需要在启动器里输密码。");
        var start = new Button
        {
            Classes = { "primary" },
            Content = "开始设备码登录",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(10, 9),
        };

        start.Click += async (_, _) =>
        {
            var id = (clientId.Text ?? "").Trim();
            if (string.IsNullOrEmpty(id))
            {
                status.Text = "需要先在 Azure 门户注册一个应用拿到 Client ID（类型选「移动和桌面应用」）。";
                return;
            }
            start.IsEnabled = false;
            try
            {
                var info = await _app.Accounts.StartMicrosoftLoginAsync(id);
                if (info is null) { status.Text = "申请设备码失败，检查网络或 Client ID。"; return; }

                status.Text = $"打开 {info.VerificationUri} 输入代码 {info.UserCode}\n正在等待你完成授权…";
                var acc = await _app.Accounts.PollMicrosoftLoginAsync(id, info);
                if (acc is null) { status.Text = "授权超时或失败，可以重试一次。"; return; }
                Created = acc;
                Close();
            }
            catch (Exception ex) { status.Text = "登录失败：" + ex.Message; }
            finally { start.IsEnabled = true; }
        };

        return Panel(clientId, status, start);
    }

    // ---------------------------------------------------------- 皮肤站

    private Control BuildThirdParty()
    {
        var api = new TextBox { Watermark = "认证服务器地址", Text = "https://littleskin.cn/api/yggdrasil" };
        var email = new TextBox { Watermark = "邮箱 / 用户名" };
        var password = new TextBox { Watermark = "密码", PasswordChar = '●' };
        var status = Hint("国内常用：LittleSkin（https://littleskin.cn/api/yggdrasil）。");

        var login = new Button
        {
            Classes = { "primary" },
            Content = "登录",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(10, 9),
        };

        login.Click += async (_, _) =>
        {
            var baseUrl = (api.Text ?? "").Trim().TrimEnd('/');
            var mail = (email.Text ?? "").Trim();
            var pass = password.Text ?? "";
            if (baseUrl.Length == 0 || mail.Length == 0 || pass.Length == 0)
            {
                status.Text = "三项都要填。";
                return;
            }
            login.IsEnabled = false;
            status.Text = "正在登录…";
            try
            {
                Created = await _app.Accounts.AddThirdPartyAsync(baseUrl, mail, pass);
                Close();
            }
            catch (Exception ex) { status.Text = "登录失败：" + ex.Message; }
            finally { login.IsEnabled = true; }
        };

        return Panel(api, email, password, status, login);
    }

    // ---------------------------------------------------------- 小工具

    private static StackPanel Panel(params Control[] children)
    {
        var sp = new StackPanel { Spacing = 9 };
        foreach (var c in children) sp.Children.Add(c);
        return sp;
    }

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 17.8,   // 中文长句需要更宽松的行高
    };

    public static async Task<Account?> ShowAsync(Window owner, AppServices app)
    {
        var dialog = new AddAccountDialog(app);
        await dialog.ShowDialog(owner);
        return dialog.Created;
    }
}
