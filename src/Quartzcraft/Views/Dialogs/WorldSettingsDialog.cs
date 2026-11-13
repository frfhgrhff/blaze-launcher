using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 启动器内世界设置（对应 G08）：直接读写 level.dat，
/// 保存前自动备份 level.dat.bak，可一键还原。
/// </summary>
public sealed class WorldSettingsDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly WorldSettings _settings;

    private readonly TextBox _name;
    private readonly ComboBox _gameMode;
    private readonly ComboBox _difficulty;
    private readonly CheckBox _allowCommands;
    private readonly TextBox _seed;
    private readonly TextBlock _hint;

    public bool Saved { get; private set; }

    public WorldSettingsDialog(AppServices app, WorldSettings settings)
        : base("世界设置", $"{settings.Folder} · 修改的是存档里的 level.dat，改完直接进游戏就生效。", 520)
    {
        _app = app;
        _settings = settings;

        _name = Input(settings.Name);
        _gameMode = new ComboBox { ItemsSource = WorldService.GameModes, SelectedItem = settings.GameMode ?? "生存", MinHeight = 34 };
        _difficulty = new ComboBox { ItemsSource = WorldService.Difficulties, SelectedItem = settings.Difficulty ?? "普通", MinHeight = 34 };
        _allowCommands = Check("允许作弊（开启命令方块与 /gamemode 等指令）", settings.AllowCommands);
        _seed = Input(settings.Seed.ToString());
        _hint = new TextBlock
        {
            Text = settings.HasPlayerData
                ? "检测到玩家数据：游戏模式会同时写入玩家档案，进入后立即生效。"
                : "未检测到玩家数据（还没进过这个世界），游戏模式将在首次进入时按世界设置生成。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        Body.Children.Add(Field("世界名称", _name, "游戏内显示的名字，也会成为存档列表标题。"));
        Body.Children.Add(Field("游戏模式", _gameMode));
        Body.Children.Add(Field("难度", _difficulty));
        Body.Children.Add(_allowCommands);
        Body.Children.Add(Field("种子", _seed, "只影响新地形生成；已生成的区块不会因为改种子而变化。"));
        Body.Children.Add(_hint);

        var restore = new Button
        {
            Content = new TextBlock { Text = "还原上次备份", FontSize = 12 },
            Classes = { "ghost" },
            Padding = new Thickness(12, 7),
        };
        ToolTip.SetTip(restore, "把 level.dat.bak 复制回 level.dat");
        restore.Click += (_, _) =>
        {
            if (_app.Worlds.RestoreBackup(_settings))
            {
                Saved = true;
                Close(true);
            }
            else SetStatus("没有找到 level.dat.bak");
        };
        Body.Children.Add(restore);

        AddCancel();
        AddFooter("保存", () =>
        {
            Save();
            return Task.CompletedTask;
        }, primary: true);
    }

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(_name.Text))
        {
            SetStatus("世界名称不能为空");
            return;
        }
        if (!long.TryParse((_seed.Text ?? "").Trim(), out var seed))
        {
            SetStatus("种子必须是整数");
            return;
        }
        _settings.Name = _name.Text!.Trim();
        _settings.GameMode = _gameMode.SelectedItem as string ?? "生存";
        _settings.Difficulty = _difficulty.SelectedItem as string ?? "普通";
        _settings.AllowCommands = _allowCommands.IsChecked == true;
        _settings.Seed = seed;
        try
        {
            _app.Worlds.SaveSettings(_settings);
            Saved = true;
            Close(true);
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message);
        }
    }
}
